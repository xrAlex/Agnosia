using System.Text.Json;
using Agnosia.Android.Commands.Handlers;
using Agnosia.Models;
using Android.Content;
using Android.Content.PM;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Gateways;

public static class AndroidProfileCommandGateway
{
    private const string LogTag = "AgnosiaProfileCommand";
    public const string ExtraTrigger = AndroidCommandContract.ExtraTrigger;
    private static readonly TimeSpan ProfilePingTimeout = TimeSpan.FromSeconds(10);

    internal static async Task<bool> CanReachWorkProfileAsync(
        AndroidActivityCommandGateway commandRunner,
        CancellationToken cancellationToken)
    {
        return (await CheckWorkProfileOwnerAsync(commandRunner, cancellationToken).ConfigureAwait(false)).Kind
               == WorkProfileOwnerCheckKind.AppIsProfileOwner;
    }

    internal static async Task<WorkProfileOwnerCheckResult> CheckWorkProfileOwnerAsync(
        AndroidActivityCommandGateway commandRunner,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var activity = commandRunner.CurrentActivity;
        if (string.IsNullOrWhiteSpace(AuthenticationUtility.GetExistingKey()))
            return new WorkProfileOwnerCheckResult(
                WorkProfileOwnerCheckKind.AuthenticationKeyMissing,
                "authKey=missing");

        if (!AgnosiaUtilities.HasWorkProfileTarget(activity))
            return new WorkProfileOwnerCheckResult(
                WorkProfileOwnerCheckKind.TargetUnavailable,
                "crossProfileTarget=missing");

        if (AndroidQueryCache.Shared.TryGetSuccessfulOwnerCheck(out var cachedOwnerCheck))
            return cachedOwnerCheck;

        var envelope = new AndroidCommandEnvelope(
            Guid.NewGuid(),
            AndroidCommandKind.ProfilePing,
            AndroidCommandTargetProfile.Work,
            AndroidCommandInteractivity.NonInteractive,
            AndroidCommandPriority.UserBlocking,
            ProfilePingTimeout,
            null);
        var commandResult = await ServiceRegistry.GetRequiredService<AndroidCommandCenter>()
            .ExecuteAsync(envelope, cancellationToken)
            .ConfigureAwait(false);
        var ownerCheck = WorkProfileOwnerCheckInterpreter.Interpret(commandResult);
        AndroidQueryCache.Shared.StoreOwnerCheckIfSuccessful(ownerCheck);
        return ownerCheck;
    }

    internal static async Task<ProfileAppsQueryResult?> QueryAppsAsync(
        AndroidActivityCommandGateway commandRunner,
        ProfileKind profile,
        bool showAll,
        CancellationToken cancellationToken)
    {
        if (profile == ProfileKind.Personal)
            return await QueryLocalAppsAsync(commandRunner.CurrentActivity, showAll, cancellationToken)
                .ConfigureAwait(false);

        return await AndroidProfileAppsPager.QueryWorkAppsPagedAsync(commandRunner, showAll, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static async Task<byte[]?> LoadAppIconAsync(
        AndroidActivityCommandGateway commandRunner,
        AppSnapshot app,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (app.IsSystem) return null;

        if (app.Profile == ProfileKind.Personal)
            return await LoadLocalAppIconAsync(
                    commandRunner.CurrentActivity,
                    app.PackageName,
                    cancellationToken)
                .ConfigureAwait(false);

        var widgetSerial = Widgets.WidgetProfile.StoredSerial;
        var request = new QueryAppIconRequest(app.PackageName);
        var envelope = new AndroidCommandEnvelope(
            Guid.NewGuid(),
            AndroidCommandKind.QueryAppIcon,
            AndroidCommandTargetProfile.Work,
            AndroidCommandInteractivity.NonInteractive,
            AndroidCommandPriority.Background,
            TimeSpan.FromSeconds(30),
            JsonSerializer.Serialize(request, CommandJsonContext.Default.QueryAppIconRequest));
        var result = await ServiceRegistry.GetRequiredService<AndroidCommandCenter>()
            .ExecuteAsync(envelope, cancellationToken)
            .ConfigureAwait(false);
        if (!result.Succeeded)
        {
            Log.Warn(LogTag, $"Failed to query work app icon through command center. package={app.PackageName}; diagnostics={result.Diagnostics}");
            return null;
        }

        var response = AndroidProfileCommandJson.Deserialize(
            result.PayloadJson, CommandJsonContext.Default.QueryAppIconResponse, $"work app icon for {app.PackageName}");
        if (result.Transport == AndroidCommandTransportKind.Activity && response?.IconPng is { Length: > 0 } icon)
            Widgets.AppWidgetCatalog.OnActivityIcons(widgetSerial, new QueryAppIconsResponse(
                new Dictionary<string, byte[]?> { [app.PackageName] = icon },
                new Dictionary<string, long> { [app.PackageName] = response.VersionCode }));
        return response?.IconPng;
    }

    internal static async Task<IReadOnlyDictionary<AppItemKey, byte[]?>> LoadAppIconsAsync(
        AndroidActivityCommandGateway commandRunner,
        IReadOnlyList<AppSnapshot> apps,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (apps.Count == 0) return new Dictionary<AppItemKey, byte[]?>();

        var icons = new Dictionary<AppItemKey, byte[]?>();
        var loadablePersonalPackageNames = apps
            .Where(app => app is { Profile: ProfileKind.Personal, IsSystem: false })
            .Select(app => app.PackageName)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var workPackageNames = apps
            .Where(app => app.Profile == ProfileKind.Work)
            .Select(app => app.PackageName)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        foreach (var app in apps.Where(static app => app.IsSystem))
            icons[AppItemKey.FromSnapshot(app)] = null;

        if (loadablePersonalPackageNames.Length > 0)
        {
            var personalIcons = await LoadLocalAppIconsAsync(
                    commandRunner.CurrentActivity,
                    loadablePersonalPackageNames,
                    cancellationToken)
                .ConfigureAwait(false);
            foreach (var (packageName, iconPng) in personalIcons)
                icons[new AppItemKey(ProfileKind.Personal, packageName)] = iconPng;
        }

        if (workPackageNames.Length <= 0) return icons;
        
        var loadableWorkPackageNames = apps
            .Where(app => app is { Profile: ProfileKind.Work, IsSystem: false })
            .Select(app => app.PackageName)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        foreach (var packageName in workPackageNames)
            icons[new AppItemKey(ProfileKind.Work, packageName)] = null;

        if (loadableWorkPackageNames.Length <= 0) return icons;

        var workIcons = await LoadWorkIconsAsync(new QueryAppIconsRequest(loadableWorkPackageNames), cancellationToken)
            .ConfigureAwait(false);
        foreach (var packageName in loadableWorkPackageNames)
            if (workIcons.TryGetValue(packageName, out var iconPng))
                icons[new AppItemKey(ProfileKind.Work, packageName)] = iconPng;
        return icons;
    }

    internal static async Task<IReadOnlyDictionary<string, byte[]?>> LoadWorkIconsAsync(
        QueryAppIconsRequest request, CancellationToken cancellationToken, bool foregroundEditor = false)
    {
        // Activity returns both the JSON payload and a legacy Bundle of the same icons.
        if (request.WidgetSize && foregroundEditor && request.PackageNames.Length > 3)
        {
            var all = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
            foreach (var batch in request.PackageNames.Chunk(3))
                foreach (var pair in await LoadWorkIconsAsync(request with { PackageNames = batch },
                             cancellationToken, true).ConfigureAwait(false))
                    all[pair.Key] = pair.Value;
            return all;
        }
        var widgetSerial = request.WidgetSize ? -1 : Widgets.WidgetProfile.StoredSerial;
        var envelope = new AndroidCommandEnvelope(
            Guid.NewGuid(),
            AndroidCommandKind.QueryAppIcons,
            AndroidCommandTargetProfile.Work,
            AndroidCommandInteractivity.NonInteractive,
            AndroidCommandPriority.Background,
            TimeSpan.FromSeconds(30),
            JsonSerializer.Serialize(request, CommandJsonContext.Default.QueryAppIconsRequest))
            { ProviderOnly = request.WidgetSize && !foregroundEditor };
        var result = await ServiceRegistry.GetRequiredService<AndroidCommandCenter>()
            .ExecuteAsync(envelope, cancellationToken)
            .ConfigureAwait(false);
        if (!result.Succeeded)
        {
            Log.Warn(LogTag, $"Failed to query work app icons through command center. diagnostics={result.Diagnostics}");
            return new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        }

        var response = AndroidProfileCommandJson.Deserialize(
            result.PayloadJson, CommandJsonContext.Default.QueryAppIconsResponse, "work app icons");
        if (!request.WidgetSize && result.Transport == AndroidCommandTransportKind.Activity && response?.Icons is not null)
            Widgets.AppWidgetCatalog.OnActivityIcons(widgetSerial, response);
        return response?.Icons ?? new Dictionary<string, byte[]?>(StringComparer.Ordinal);
    }

    internal static async Task<IReadOnlyList<string>> QueryWorkCrossProfilePackagesAsync(
        AndroidActivityCommandGateway commandRunner,
        CancellationToken cancellationToken)
    {
        var result = await ExecuteWorkRefreshCommandAsync(
                AndroidCommandKind.QueryCrossProfilePackages,
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Succeeded)
        {
            Log.Warn(LogTag, $"Failed to query work cross-profile packages through command center. diagnostics={result.Diagnostics}");
            return [];
        }

        return AndroidPackageAccessPolicy.ApplyRequiredCrossProfilePackages(
            ReadStringArrayPayload(result.PayloadJson, AndroidCommandContract.ResultInteractionPackages));
    }

    internal static async Task<IReadOnlyList<AppLogEntry>> QueryWorkLogsAsync(
        AndroidActivityCommandGateway commandRunner,
        CancellationToken cancellationToken)
    {
        var result = await ExecuteWorkRefreshCommandAsync(
                AndroidCommandKind.QueryLogs,
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Succeeded)
        {
            Log.Warn(LogTag, $"Failed to query work logs through command center. diagnostics={result.Diagnostics}");
            return [];
        }

        var logsJson = ReadPayloadString(result.PayloadJson, AndroidCommandContract.ResultLogsJson);
        return AndroidProfileCommandJson.Deserialize(logsJson, AndroidApiJsonContext.Default.ListAppLogEntry, "work logs") ?? [];
    }

    internal static async Task<WorkProfilePermissionQueryResult> QueryWorkPermissionsAsync(
        AndroidActivityCommandGateway commandRunner,
        CancellationToken cancellationToken)
    {
        var commandResult = await ExecuteWorkRefreshCommandAsync(
                AndroidCommandKind.QueryPermissions,
                cancellationToken)
            .ConfigureAwait(false);
        if (!commandResult.Succeeded)
        {
            Log.Warn(LogTag, $"Failed to query work permissions through command center. diagnostics={commandResult.Diagnostics}");
            throw new InvalidOperationException("Не удалось прочитать разрешения рабочего профиля.");
        }

        if (!TryReadPayloadBoolean(commandResult.PayloadJson, AndroidCommandContract.ResultUsageStatsAccess, out var usageStatsAccess)
            || !TryReadPayloadBoolean(commandResult.PayloadJson, AndroidCommandContract.ResultPackageInstallAccess, out var packageInstallAccess)
            || !TryReadPayloadBoolean(commandResult.PayloadJson, AndroidCommandContract.ResultAllFilesAccess, out var allFilesAccess))
            throw new InvalidOperationException("Рабочий профиль вернул неполное состояние разрешений.");

        var permissions = new WorkProfilePermissionQueryResult(
            usageStatsAccess,
            packageInstallAccess,
            allFilesAccess);
        AndroidQueryCache.Shared.SetBoolean(AgnosiaActions.QueryUsageStatsAccess, permissions.UsageStatsAccess);
        AndroidQueryCache.Shared.SetBoolean(AgnosiaActions.QueryPackageInstallAccess, permissions.PackageInstallAccess);
        AndroidQueryCache.Shared.SetBoolean(AgnosiaActions.QueryAllFilesAccess, permissions.AllFilesAccess);
        return permissions;
    }

    internal static Task<bool> QueryWorkUsageStatsAccessAsync(
        AndroidActivityCommandGateway commandRunner,
        CancellationToken cancellationToken)
    {
        return QueryWorkPermissionBooleanAsync(
            commandRunner,
            AgnosiaActions.QueryUsageStatsAccess,
            permissions => permissions.UsageStatsAccess,
            cancellationToken);
    }

    internal static Task<bool> QueryWorkPackageInstallAccessAsync(
        AndroidActivityCommandGateway commandRunner,
        CancellationToken cancellationToken)
    {
        return QueryWorkPermissionBooleanAsync(
            commandRunner,
            AgnosiaActions.QueryPackageInstallAccess,
            permissions => permissions.PackageInstallAccess,
            cancellationToken);
    }

    internal static Task<bool> QueryWorkAllFilesAccessAsync(
        AndroidActivityCommandGateway commandRunner,
        CancellationToken cancellationToken)
    {
        return QueryWorkPermissionBooleanAsync(
            commandRunner,
            AgnosiaActions.QueryAllFilesAccess,
            permissions => permissions.AllFilesAccess,
            cancellationToken);
    }

    internal static Task<OperationResult> EnableSystemAppInWorkProfileAsync(
        AndroidActivityCommandGateway commandRunner,
        string packageName,
        string successMessage,
        CancellationToken cancellationToken)
    {
        var intent = CreateSystemPackageIntent(AgnosiaActions.InstallPackage, packageName);
        return RunWorkPackageOperationAsync(commandRunner, intent, successMessage, cancellationToken);
    }

    internal static async Task<OperationResult> UpdateAgnosiaInWorkProfileAsync(
        AndroidActivityCommandGateway commandRunner,
        CancellationToken cancellationToken)
    {
        var activity = commandRunner.CurrentActivity;
        var sourceResolution = await ResolveInstalledPackageSourceAsync(
                activity.PackageManager,
                activity.PackageName,
                cancellationToken)
            .ConfigureAwait(false);
        if (!sourceResolution.Succeeded)
            return OperationResult.Failure("Android не смог определить APK Agnosia для обновления рабочего профиля.");

        var intent = new Intent(AgnosiaActions.InstallPackage);
        intent.PutExtra(AndroidCommandContract.ExtraPackage, activity.PackageName);
        intent.PutExtra(AndroidCommandContract.ExtraIsSystem, false);
        intent.PutExtra(AndroidCommandContract.ExtraApk, sourceResolution.SourceDirectory);
        intent.PutExtra(AndroidCommandContract.ExtraSplitApks, sourceResolution.SplitApks);
        return await commandRunner.RunPackageOperationAsync(
                intent,
                true,
                cancellationToken,
                "Agnosia обновлена в рабочем профиле.")
            .ConfigureAwait(false);
    }

    internal static Task<OperationResult> HideSystemAppInWorkProfileAsync(
        AndroidActivityCommandGateway commandRunner,
        string packageName,
        string successMessage,
        CancellationToken cancellationToken)
    {
        var intent = CreateSystemPackageIntent(AgnosiaActions.UninstallPackage, packageName);
        return RunWorkPackageOperationAsync(commandRunner, intent, successMessage, cancellationToken);
    }

    internal static async Task<(OperationResult Result, string? KeyboardId)> SetPackageHiddenInWorkProfileAsync(
        string packageName,
        bool hidden,
        string successMessage,
        CancellationToken cancellationToken,
        bool afterInstall = false)
    {
        var envelope = new AndroidCommandEnvelope(Guid.NewGuid(),
            hidden ? AndroidCommandKind.FreezePackage : AndroidCommandKind.UnfreezePackage,
            AndroidCommandTargetProfile.Work, AndroidCommandInteractivity.NonInteractive, AndroidCommandPriority.Mutation,
            TimeSpan.FromSeconds(30),
            JsonSerializer.Serialize(new SetPackageHiddenRequest(packageName, afterInstall), CommandJsonContext.Default.SetPackageHiddenRequest));
        var center = ServiceRegistry.GetRequiredService<AndroidCommandCenter>();
        var result = await center.ExecuteAsync(envelope, cancellationToken).ConfigureAwait(false);
        if (result.ErrorCode == "outcome_unknown" && !cancellationToken.IsCancellationRequested)
        {
            // Read behind the work-side session gate; never repeat an uncertain mutation.
            var query = envelope with
            {
                CorrelationId = Guid.NewGuid(),
                Kind = AndroidCommandKind.QueryPackageState,
                Priority = AndroidCommandPriority.UserBlocking,
                PayloadJson = JsonSerializer.Serialize(new PackageStateQuery(packageName), CommandJsonContext.Default.PackageStateQuery)
            };
            var state = await center.ExecuteAsync(query, cancellationToken).ConfigureAwait(false);
            if (PackageStateResultInterpreter.ReadSnapshot(state, packageName).ConfirmsManualVisibility(hidden))
                return (OperationResult.Success(successMessage), null);
        }
        if (!result.Succeeded) return (OperationResult.Failure(result.Message), null);
        var keyboard = hidden ? null : KeyboardInventory.ReadRestoredId(result.PayloadJson, packageName);
        return (OperationResult.Success(successMessage), keyboard);
    }

    internal static async Task<OperationResult> RevokeRuntimePermissionsInWorkProfileAsync(
        AndroidActivityCommandGateway commandRunner,
        string packageName,
        IReadOnlyList<string> permissions,
        CancellationToken cancellationToken,
        bool clearPolicy = false)
    {
        var intent = new Intent(AgnosiaActions.RevokeRuntimePermissions);
        intent.PutExtra(AndroidCommandContract.ExtraPackage, packageName);
        intent.PutExtra(AndroidCommandContract.ExtraPermissions, permissions.ToArray());
        intent.PutExtra(AndroidCommandContract.ExtraClearPermissionPolicy, clearPolicy);

        var result = await commandRunner.StartActivityForResultAsync(
                intent,
                true,
                cancellationToken)
            .ConfigureAwait(false);
        return AndroidActivityResultApi.ToVoidOperationResult(
            result,
              clearPolicy ? "Запрет снят. Приложение сможет снова запросить доступ." : "Разрешение запрещено.");
    }

    internal static async Task<OperationResult> RevokeGrantedPermissionInWorkProfileAsync(
        AndroidActivityCommandGateway commandRunner,
        string packageName,
        string permission,
        CancellationToken cancellationToken)
    {
        var intent = new Intent(AgnosiaActions.RevokeRuntimePermissions);
        intent.PutExtra(AndroidCommandContract.ExtraPackage, packageName);
        intent.PutExtra(AndroidCommandContract.ExtraPermissions, new[] { permission });
        intent.PutExtra(AndroidCommandContract.ExtraRevokeWithoutPolicy, true);

        var result = await commandRunner.StartActivityForResultAsync(intent, true, cancellationToken)
            .ConfigureAwait(false);
        return AndroidActivityResultApi.ToVoidOperationResult(result,
            "Доступ отозван. Приложение сможет снова запросить его.");
    }

    internal static async Task<OperationResult> SetCrossProfileInteractionAsync(
        AndroidActivityCommandGateway commandRunner,
        string[] packages,
        string successMessage,
        CancellationToken cancellationToken)
    {
        var intent = new Intent(AgnosiaActions.SetCrossProfileInteraction);
        intent.PutExtra(AndroidCommandContract.ExtraPackages,
            AndroidPackageAccessPolicy.ApplyRequiredCrossProfilePackages(packages));
        var result = await commandRunner.StartActivityForResultAsync(
                intent,
                true,
                cancellationToken)
            .ConfigureAwait(false);
        if (result.ResultCode == Result.Canceled)
            return OperationResult.Failure(
                AndroidActivityResultApi.ExtractError(result)
                ?? "Android отклонил изменение межпрофильной политики.");

        return result.Data?.GetBooleanExtra(AndroidCommandContract.ResultToggleSuccess, false) == true
            ? OperationResult.Success(successMessage)
            : OperationResult.Failure("Android отклонил изменение межпрофильной политики.");
    }

    internal static async Task<OperationResult> SetLockdownEnabledAsync(
        AndroidActivityCommandGateway commandRunner,
        bool enabled,
        CancellationToken cancellationToken)
    {
        var intent = new Intent(AgnosiaActions.SetLockdownEnabled);
        intent.PutExtra(AndroidCommandContract.ExtraPreferenceBoolean, enabled);
        var result = await commandRunner.StartActivityForResultAsync(
                intent,
                true,
                cancellationToken)
            .ConfigureAwait(false);
        return AndroidActivityResultApi.ToVoidOperationResult(
            result,
            enabled ? "Lockdown включён." : "Lockdown выключен.");
    }

    internal static async Task<OperationResult> SetLockdownInternetAccessAsync(
        AndroidActivityCommandGateway commandRunner,
        string packageName,
        bool blocked,
        CancellationToken cancellationToken)
    {
        var intent = new Intent(AgnosiaActions.SetLockdownInternetAccess);
        intent.PutExtra(AndroidCommandContract.ExtraPackage, packageName);
        intent.PutExtra(AndroidCommandContract.ExtraInternetBlocked, blocked);
        var result = await commandRunner.StartActivityForResultAsync(
                intent,
                true,
                cancellationToken)
            .ConfigureAwait(false);
        return AndroidActivityResultApi.ToVoidOperationResult(
            result,
            blocked ? "Интернет приложения заблокирован." : "Интернет приложения разблокирован.");
    }

    public static async Task<OperationResult> SynchronizeBooleanToWorkProfileAsync(
        Context context,
        string name,
        bool value,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        AgnosiaRuntime.Initialize(context);
        var envelope = new AndroidCommandEnvelope(
            Guid.NewGuid(),
            AndroidCommandKind.SynchronizePreference,
            AndroidCommandTargetProfile.Work,
            AndroidCommandInteractivity.NonInteractive,
            AndroidCommandPriority.Mutation,
            TimeSpan.FromSeconds(30),
            JsonSerializer.Serialize(new SynchronizePreferenceRequest(name, value),
                CommandJsonContext.Default.SynchronizePreferenceRequest));
        var result = await ServiceRegistry.GetRequiredService<AndroidCommandCenter>()
            .ExecuteAsync(envelope, cancellationToken).ConfigureAwait(false);
        return result.Succeeded
            ? OperationResult.Success("Настройка применена в рабочем профиле.")
            : OperationResult.Failure(result.Message);
    }

    private static async Task<bool> QueryWorkPermissionBooleanAsync(
        AndroidActivityCommandGateway commandRunner,
        string action,
        Func<WorkProfilePermissionQueryResult, bool> selectValue,
        CancellationToken cancellationToken)
    {
        if (AndroidQueryCache.Shared.TryGetBoolean(action, out var cachedValue)) return cachedValue;

        var permissions = await QueryWorkPermissionsAsync(commandRunner, cancellationToken)
            .ConfigureAwait(false);
        var value = selectValue(permissions);
        AndroidQueryCache.Shared.SetBoolean(action, value);
        return value;
    }

    private static Task<AndroidCommandResultEnvelope> ExecuteWorkRefreshCommandAsync(
        AndroidCommandKind kind,
        CancellationToken cancellationToken)
    {
        var envelope = new AndroidCommandEnvelope(
            Guid.NewGuid(),
            kind,
            AndroidCommandTargetProfile.Work,
            AndroidCommandInteractivity.NonInteractive,
            AndroidCommandPriority.Refresh,
            TimeSpan.FromSeconds(10),
            null);

        return ServiceRegistry.GetRequiredService<AndroidCommandCenter>()
            .ExecuteAsync(envelope, cancellationToken);
    }

    private static string? ReadPayloadString(string? payloadJson, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return null;

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.TryGetProperty(propertyName, out var property)
                   && property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null;
        }
        catch (JsonException exception)
        {
            Log.Warn(LogTag, $"Failed to parse command payload '{propertyName}': {exception.Message}");
            return null;
        }
    }

    private static bool TryReadPayloadBoolean(string? payloadJson, string propertyName, out bool value)
    {
        value = false;
        if (string.IsNullOrWhiteSpace(payloadJson)) return false;

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            if (!document.RootElement.TryGetProperty(propertyName, out var property)
                || property.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
                return false;

            value = property.GetBoolean();
            return true;
        }
        catch (JsonException exception)
        {
            Log.Warn(LogTag, $"Failed to parse command payload '{propertyName}': {exception.Message}");
            return false;
        }
    }

    private static string[] ReadStringArrayPayload(string? payloadJson, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return [];

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
                return ReadStringArray(root);

            return root.TryGetProperty(propertyName, out var property)
                ? ReadStringArray(property)
                : [];
        }
        catch (JsonException exception)
        {
            Log.Warn(LogTag, $"Failed to parse command payload '{propertyName}': {exception.Message}");
            return [];
        }
    }

    private static string[] ReadStringArray(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array) return [];

        return element.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString())
            .OfType<string>()
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToArray();
    }

    private static async Task<OperationResult> RunWorkPackageOperationAsync(
        AndroidActivityCommandGateway commandRunner,
        Intent intent,
        string successMessage,
        CancellationToken cancellationToken)
    {
        var result = await commandRunner.StartActivityForResultAsync(
                intent,
                true,
                cancellationToken)
            .ConfigureAwait(false);
        return AndroidActivityResultApi.ToPackageOperationResult(result, successMessage);
    }

    private static Task<ProfileAppsQueryResult?> QueryLocalAppsAsync(
        Context context,
        bool showAll,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (context.PackageManager is not { } packageManager)
            {
                Log.Warn(LogTag, "PackageManager unavailable; could not query local apps.");
                return null;
            }

            var apps = AndroidAppInventoryApi.QueryInstalledApps(
                context,
                packageManager,
                AndroidSystemApi.GetDevicePolicyManager(context),
                null,
                showAll,
                cancellationToken: cancellationToken);
            return new ProfileAppsQueryResult(apps, []);
        }, cancellationToken);
    }

    private static Task<byte[]?> LoadLocalAppIconAsync(
        Context context,
        string packageName,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return context.PackageManager is { } packageManager
                ? AndroidAppIconWarmupQueue.TryLoadCachedOrQueue(context, packageManager, packageName)
                : null;
        }, cancellationToken);
    }

    private static Task<IReadOnlyDictionary<string, byte[]?>> LoadLocalAppIconsAsync(
        Context context,
        IReadOnlyList<string> packageNames,
        CancellationToken cancellationToken)
    {
        return Task.Run<IReadOnlyDictionary<string, byte[]?>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var icons = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
            if (context.PackageManager is not { } packageManager)
            {
                foreach (var packageName in packageNames) icons[packageName] = null;

                return icons;
            }

            foreach (var packageName in packageNames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                icons[packageName] = AndroidAppIconWarmupQueue.TryLoadCachedOrQueue(
                    context,
                    packageManager,
                    packageName);
            }

            return icons;
        }, cancellationToken);
    }

    private static Task<PackageSourceResolution> ResolveInstalledPackageSourceAsync(
        PackageManager? packageManager,
        string? packageName,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return AndroidPackageApi.TryResolveInstalledPackageSource(
                packageManager,
                packageName,
                out var sourceDirectory,
                out var splitApks)
                ? new PackageSourceResolution(true, sourceDirectory, splitApks)
                : new PackageSourceResolution(false, null, []);
        }, cancellationToken);
    }

    private static Intent CreateSystemPackageIntent(string action, string packageName)
    {
        var intent = new Intent(action);
        intent.PutExtra(AndroidCommandContract.ExtraPackage, packageName);
        intent.PutExtra(AndroidCommandContract.ExtraIsSystem, true);
        return intent;
    }

    private static WorkProfileOwnerCheckResult InterpretProfilePingResult(AndroidActivityResult result)
    {
        if (result.Data?.GetBooleanExtra(AndroidCommandContract.ResultProfileOwnerCheckPerformed, false) == true)
        {
            if (!AuthenticationUtility.CheckIntent(result.Data))
                return new WorkProfileOwnerCheckResult(
                    WorkProfileOwnerCheckKind.Unreachable,
                    "profilePing=unsignedOwnerCheck");

            var isProfileOwner = result.Data.GetBooleanExtra(AndroidCommandContract.ResultIsProfileOwner, false);
            var appVersionCode = result.Data.GetLongExtra(AndroidCommandContract.ResultAppVersionCode, 0);
            var appVersionName = result.Data.GetStringExtra(AndroidCommandContract.ResultAppVersionName);
            return isProfileOwner
                ? new WorkProfileOwnerCheckResult(
                    WorkProfileOwnerCheckKind.AppIsProfileOwner,
                    "inProfileOwnerCheck=true",
                    appVersionCode,
                    appVersionName)
                : new WorkProfileOwnerCheckResult(
                    WorkProfileOwnerCheckKind.AppInstalledButNotOwner,
                    "inProfileOwnerCheck=false",
                    appVersionCode,
                    appVersionName);
        }

        var error = AndroidActivityResultApi.ExtractError(result);
        return new WorkProfileOwnerCheckResult(
            WorkProfileOwnerCheckKind.Unreachable,
            string.IsNullOrWhiteSpace(error)
                ? $"profilePing=result:{result.ResultCode}"
                : $"profilePing=result:{result.ResultCode}; error={error}");
    }

    private sealed record PackageSourceResolution(
        bool Succeeded,
        string? SourceDirectory,
        string[] SplitApks);
}

internal sealed record ProfileAppsQueryResult(
    IReadOnlyList<AppServiceModel> Apps,
    IReadOnlyList<string> InteractionPackages);

internal sealed record WorkProfilePermissionQueryResult(
    bool UsageStatsAccess,
    bool PackageInstallAccess,
    bool AllFilesAccess)
{
    public static WorkProfilePermissionQueryResult Empty { get; } = new(false, false, false);
}
