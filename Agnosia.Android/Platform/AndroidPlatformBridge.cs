using Agnosia.Models;
using Agnosia.Platform;
using Agnosia.Android.Commands.Handlers;
using Agnosia.Android.Permissions;
using System.Text.Json;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace Agnosia.Android.Platform;

public sealed partial class AndroidPlatformBridge : IPlatformBridge, IWidgetPlatformService
{
    private readonly IAndroidActivityHostAccessor _activityHostAccessor;
    private readonly AndroidActivityCommandGateway _commandRunner;
    private readonly AndroidDashboardReader _dashboardReader;
    private readonly AndroidPermissionCoordinator _permissionCoordinator;
    private readonly AndroidAppCommandCoordinator _appCommandCoordinator;
    private readonly AndroidModuleCoordinator _moduleCoordinator;
    private readonly AndroidProvisioningCoordinator _provisioningCoordinator;
    private readonly AndroidSettingsCoordinator _settingsCoordinator;

    internal AndroidPlatformBridge(
        IAndroidActivityHostAccessor activityHostAccessor,
        AndroidActivityCommandGateway commandRunner,
        AndroidDashboardReader dashboardReader,
        AndroidPermissionCoordinator permissionCoordinator,
        AndroidAppCommandCoordinator appCommandCoordinator,
        AndroidModuleCoordinator moduleCoordinator,
        AndroidProvisioningCoordinator provisioningCoordinator,
        AndroidSettingsCoordinator settingsCoordinator)
    {
        _activityHostAccessor = activityHostAccessor;
        _commandRunner = commandRunner;
        _dashboardReader = dashboardReader;
        _permissionCoordinator = permissionCoordinator;
        _appCommandCoordinator = appCommandCoordinator;
        _moduleCoordinator = moduleCoordinator;
        _provisioningCoordinator = provisioningCoordinator;
        _settingsCoordinator = settingsCoordinator;
    }

    public void AttachActivity(IAndroidActivityHost activityHost)
    {
        _activityHostAccessor.Attach(activityHost);
    }

    public void DetachActivity()
    {
        _activityHostAccessor.Detach();
    }

    public Task<DashboardSnapshot> LoadDashboardAsync(CancellationToken cancellationToken = default)
    {
        return _dashboardReader.LoadDashboardAsync(cancellationToken);
    }

    public Task<DashboardSnapshot> LoadDashboardProfileAsync(CancellationToken cancellationToken = default)
    {
        return _dashboardReader.LoadDashboardProfileAsync(cancellationToken);
    }

    public Task<DashboardAppInventorySnapshot> LoadAppInventoryAsync(
        DashboardSnapshot profileSnapshot,
        CancellationToken cancellationToken = default)
    {
        return _dashboardReader.LoadAppInventoryAsync(profileSnapshot, cancellationToken);
    }

    public Task<AppSnapshot?> LoadAppRiskAsync(
        AppSnapshot app, bool analyzeCode, CancellationToken cancellationToken = default)
        => QueryAppRiskAsync(app, analyzeCode, false, cancellationToken);

    public Task<AppSnapshot?> LoadBackgroundAppRiskAsync(AppSnapshot app, CancellationToken cancellationToken)
        => QueryAppRiskAsync(app, true, true, cancellationToken);

    private static async Task<AppSnapshot?> QueryAppRiskAsync(
        AppSnapshot app, bool analyzeCode, bool background, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (app.IsSystem || !AppRiskCommandContract.IsValidPackageName(app.PackageName)) return null;

        if (app.Profile == ProfileKind.Personal)
        {
            var result = await Task.Run(() => Packages.AndroidAppInventoryApi.QueryAppRiskAsync(
                global::Android.App.Application.Context, app.PackageName, analyzeCode, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return AppRiskCommandContract.Apply(app, result);
        }
        if (app.Profile != ProfileKind.Work) return null;

        var operationId = analyzeCode ? Guid.NewGuid() : Guid.Empty;
        var center = ServiceRegistry.GetRequiredService<AndroidCommandCenter>();
        AndroidCommandEnvelope CreateRequest(bool poll = false, bool cancel = false) =>
            new(Guid.NewGuid(), AndroidCommandKind.QueryAppRisk,
                AndroidCommandTargetProfile.Work, AndroidCommandInteractivity.NonInteractive,
                AndroidCommandPriority.Background, poll || cancel ? TimeSpan.FromMilliseconds(1500)
                    : analyzeCode ? TimeSpan.FromSeconds(22) : TimeSpan.FromSeconds(30),
                JsonSerializer.Serialize(new AppRiskRequest(app.PackageName, analyzeCode, operationId, poll, cancel),
                CommandJsonContext.Default.AppRiskRequest)) { ProviderOnly = background || poll || cancel };

        AndroidCommandResultEnvelope response;
        try
        {
            var pollingStarted = false;
            response = await center.ExecuteAsync(CreateRequest(), cancellationToken).ConfigureAwait(false);
            for (var attempt = 0; background && !response.Succeeded &&
                 AppRiskCommandContract.BackgroundStartDelay(response.ErrorCode, attempt) is { } delay; attempt++)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                response = await center.ExecuteAsync(CreateRequest(), cancellationToken).ConfigureAwait(false);
            }
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            while ((response.Succeeded && response.PayloadJson == AppRiskCommandContract.PendingPayload)
                   || (!response.Succeeded && AppRiskCommandContract.IsTransientPollFailure(response.ErrorCode)
                       && pollingStarted))
            {
                if (!analyzeCode || deadline.Elapsed >= TimeSpan.FromSeconds(22))
                    throw new TimeoutException("Проверка приложения не завершилась вовремя.");
                await Task.Delay(TimeSpan.FromMilliseconds(background ? 400 : 300), cancellationToken).ConfigureAwait(false);
                pollingStarted = true;
                response = await center.ExecuteAsync(CreateRequest(poll: true), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (System.OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (analyzeCode) _ = CancelRemoteAsync(center, CreateRequest(cancel: true));
            throw;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!response.Succeeded) throw new InvalidOperationException(response.Message);
        if (response.PayloadJson is null
            || System.Text.Encoding.UTF8.GetByteCount(response.PayloadJson) > AppRiskCommandContract.MaxResponseBytes)
            throw new InvalidOperationException("Не удалось получить результат проверки приложения.");
        var model = JsonSerializer.Deserialize(response.PayloadJson, CommandJsonContext.Default.AppServiceModel);
        return AppRiskCommandContract.Apply(app, model);
    }

    private static async Task CancelRemoteAsync(AndroidCommandCenter center, AndroidCommandEnvelope request)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await center.ExecuteAsync(request, timeout.Token).ConfigureAwait(false); }
        catch (Exception) { /* The remote operation also has its own deadline. */ }
    }

    public Task<byte[]?> LoadAppIconAsync(
        AppSnapshot app,
        CancellationToken cancellationToken = default)
    {
        return _dashboardReader.LoadAppIconAsync(app, cancellationToken);
    }

    public Task<IReadOnlyDictionary<AppItemKey, byte[]?>> LoadAppIconsAsync(
        IReadOnlyList<AppSnapshot> apps,
        CancellationToken cancellationToken = default)
    {
        return _dashboardReader.LoadAppIconsAsync(apps, cancellationToken);
    }

    public Task<IReadOnlyList<AppLogEntry>> LoadRecentLogsAsync(CancellationToken cancellationToken = default)
    {
        return _dashboardReader.LoadRecentLogsAsync(cancellationToken);
    }

    public Task<OperationResult> ClearRecentLogsAsync(CancellationToken cancellationToken = default)
        => _dashboardReader.ClearRecentLogsAsync(cancellationToken);

    public Task<IReadOnlyList<PermissionSnapshot>> LoadPermissionsAsync(CancellationToken cancellationToken = default)
    {
        return _permissionCoordinator.LoadPermissionsAsync(cancellationToken);
    }

    public Task<OperationResult> RequestPermissionAsync(PermissionKind permission,
        CancellationToken cancellationToken = default)
    {
        return _permissionCoordinator.RequestPermissionAsync(permission, cancellationToken);
    }

    public Task<OperationResult> OpenAppDetailsSettingsAsync(ProfileKind profile, CancellationToken cancellationToken = default)
    {
        return _permissionCoordinator.OpenAppDetailsSettingsAsync(profile, cancellationToken);
    }

    public Task<OperationResult> RevokeRuntimePermissionsAsync(
        AppSnapshot app,
        CancellationToken cancellationToken = default)
    {
        if (app.RuntimePermissions is not { Count: > 0 } runtimePermissions)
            return Task.FromResult(OperationResult.Success("У приложения нет runtime-разрешений для отзыва."));

        if (app.Profile != ProfileKind.Work)
            return Task.FromResult(OperationResult.Failure(
                "Runtime-разрешения можно отзывать только у приложений рабочего профиля."));

        return AndroidProfileCommandGateway.RevokeRuntimePermissionsInWorkProfileAsync(
            _commandRunner,
            app.PackageName,
            runtimePermissions,
            cancellationToken);
    }

    public Task<bool> LoadOnboardingCompletedAsync(CancellationToken cancellationToken = default)
    {
        return _settingsCoordinator.LoadOnboardingCompletedAsync(cancellationToken);
    }

    public async Task<OperationResult> CompleteOnboardingAsync(CancellationToken cancellationToken = default)
    {
        var result = await _settingsCoordinator.CompleteOnboardingAsync(cancellationToken).ConfigureAwait(false);
        // Only the explicit end of setup should bring up another system screen. A canceled
        // keyboard prompt must not block onboarding or appear on every subsequent refresh.
        if (result.Succeeded)
            await _appCommandCoordinator.PrepareInitialKeyboardAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    public Task<OperationResult> StartProvisioningAsync(CancellationToken cancellationToken = default)
    {
        return _provisioningCoordinator.StartProvisioningAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AppPermissionSnapshot>> LoadAppPermissionsAsync(AppSnapshot app,
        CancellationToken cancellationToken = default)
    {
        if (app.Profile != ProfileKind.Work)
            return await Task.Run(() => AndroidAppPermissionReader.Read(global::Android.App.Application.Context,
                app.PackageName), cancellationToken).ConfigureAwait(false);

        var envelope = new AndroidCommandEnvelope(Guid.NewGuid(), AndroidCommandKind.QueryAppPermissions,
            AndroidCommandTargetProfile.Work, AndroidCommandInteractivity.NonInteractive,
            AndroidCommandPriority.UserBlocking, TimeSpan.FromSeconds(30),
            JsonSerializer.Serialize(new AppPermissionsRequest(app.PackageName), CommandJsonContext.Default.AppPermissionsRequest));
        var result = await ServiceRegistry.GetRequiredService<AndroidCommandCenter>()
            .ExecuteAsync(envelope, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded) throw new InvalidOperationException(result.Message);
        return JsonSerializer.Deserialize(result.PayloadJson ?? "null", CommandJsonContext.Default.AppPermissionSnapshotArray)
            ?? throw new InvalidOperationException("Android не вернул состояния разрешений.");
    }

    public Task<OperationResult> SetAppPermissionDeniedAsync(AppSnapshot app, string permission, bool denied,
        CancellationToken cancellationToken = default)
    {
        if (app.Profile != ProfileKind.Work || string.IsNullOrWhiteSpace(permission))
            return Task.FromResult(OperationResult.Failure("Запрет доступен только в рабочем профиле."));
        return AndroidProfileCommandGateway.RevokeRuntimePermissionsInWorkProfileAsync(
            _commandRunner, app.PackageName, [permission], cancellationToken, clearPolicy: !denied);
    }

    public Task<OperationResult> RevokeAppPermissionAsync(AppSnapshot app, string permission,
        CancellationToken cancellationToken = default)
    {
        if (app.Profile != ProfileKind.Work || string.IsNullOrWhiteSpace(permission))
            return Task.FromResult(OperationResult.Failure("Отзыв доступен только в рабочем профиле."));
        return AndroidProfileCommandGateway.RevokeGrantedPermissionInWorkProfileAsync(
            _commandRunner, app.PackageName, permission, cancellationToken);
    }

    public Task PrepareDashboardRefreshAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ProviderTransportOptions.Enabled)
            ServiceRegistry.GetRequiredService<CommandAccessCoordinator>().RetryOnExplicitRefresh();
        return Task.CompletedTask;
    }

    public Task<OperationResult> StartDirectProvisioningAsync(CancellationToken cancellationToken = default)
    {
        return _provisioningCoordinator.StartDirectProvisioningAsync(cancellationToken);
    }

    public bool SupportsOfflineProvisioning => AndroidProvisioningApi.SupportsOfflineProvisioning;

    public Task<OperationResult> StartOfflineProvisioningAsync(CancellationToken cancellationToken = default)
    {
        return _provisioningCoordinator.StartOfflineProvisioningAsync(cancellationToken);
    }

    public async Task<OperationResult> OpenWorkProfileSettingsAsync(CancellationToken cancellationToken = default)
    {
        return await _provisioningCoordinator.OpenWorkProfileSettingsAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<OperationResult> InstallWorkApkAsync(CancellationToken cancellationToken = default)
        => _appCommandCoordinator.InstallWorkApkAsync(cancellationToken);

    public Task<OperationResult> CloneAsync(AppSnapshot app, CancellationToken cancellationToken = default)
    {
        return _appCommandCoordinator.CloneAsync(app, forMove: false, cancellationToken);
    }

    public Task<OperationResult> CloneForMoveAsync(AppSnapshot app, CancellationToken cancellationToken = default)
    {
        return _appCommandCoordinator.CloneAsync(app, forMove: true, cancellationToken);
    }

    public Task<OperationResult> VerifyWorkCopyAsync(
        AppSnapshot app,
        CancellationToken cancellationToken = default)
    {
        return _appCommandCoordinator.VerifyWorkCopyAsync(app, cancellationToken);
    }

    public Task<OperationResult> UninstallAsync(AppSnapshot app, CancellationToken cancellationToken = default)
    {
        return _appCommandCoordinator.UninstallAsync(app, cancellationToken);
    }

    public async Task<OperationResult> SetFrozenAsync(AppSnapshot app, bool hidden,
        CancellationToken cancellationToken = default)
    {
        var result = await _appCommandCoordinator.SetFrozenAsync(app, hidden, cancellationToken).ConfigureAwait(false);
        if (result.Succeeded && app.Profile == ProfileKind.Work)
            Widgets.AppWidgetCatalog.OnStatusChanged(app.PackageName,
                hidden ? Widgets.WidgetStatus.Frozen : Widgets.WidgetStatus.AndroidManaged);
        return result;
    }

    public async Task<OperationResult> ForceFreezeAsync(AppSnapshot app, CancellationToken cancellationToken = default)
    {
        var result = await _appCommandCoordinator.ForceFreezeAsync(app, cancellationToken).ConfigureAwait(false);
        if (result.Succeeded)
            Widgets.AppWidgetCatalog.OnStatusChanged(app.PackageName, Widgets.WidgetStatus.Frozen);
        return result;
    }

    public Task<OperationResult> LaunchAsync(AppSnapshot app, CancellationToken cancellationToken = default)
    {
        return _appCommandCoordinator.LaunchAsync(app, cancellationToken);
    }

    public Task<OperationResult> SetInteractionAccessAsync(AppSnapshot app, bool enabled,
        CancellationToken cancellationToken = default)
    {
        return _appCommandCoordinator.SetInteractionAccessAsync(app, enabled, cancellationToken);
    }

    public Task<OperationResult> SetLockdownInternetAccessAsync(AppSnapshot app, bool blocked,
        CancellationToken cancellationToken = default)
    {
        return _appCommandCoordinator.SetLockdownInternetAccessAsync(app, blocked, cancellationToken);
    }

    public void SetCommandTransportPreference(CommandTransportPreference preference)
    {
        ProviderTransportOptions.SetCurrentPreference(preference);
        if (ProviderTransportOptions.Enabled)
            MainActivity.PrepareCommandAccessForPreferenceChange();
    }

    public Task<OperationResult> SaveSettingsAsync(AppSettingsSnapshot settings,
        CancellationToken cancellationToken = default)
    {
        return _settingsCoordinator.SaveSettingsAsync(settings, includeModuleSettings: true, cancellationToken);
    }

    public async Task<(bool SavedLocally, OperationResult Result)> SaveDashboardSettingsAsync(
        AppSettingsSnapshot settings, CancellationToken cancellationToken = default)
    {
        // The local store throws on write failure. The returned result describes work profile sync.
        var result = await _settingsCoordinator.SaveSettingsAsync(settings, includeModuleSettings: false, cancellationToken)
            .ConfigureAwait(false);
        return (true, result);
    }

    public Task<OperationResult> OpenDocumentsUiAsync(CancellationToken cancellationToken = default)
    {
        return _settingsCoordinator.OpenDocumentsUiAsync(cancellationToken);
    }

    public Task<IReadOnlyList<AgnosiaModuleSnapshot>> LoadModulesAsync(CancellationToken cancellationToken = default)
    {
        return _moduleCoordinator.LoadModulesAsync(cancellationToken);
    }

    public Task<IReadOnlyList<AgnosiaModuleSnapshot>> LoadModulesAsync(
        IReadOnlyList<PermissionSnapshot> permissions,
        CancellationToken cancellationToken = default)
    {
        return _moduleCoordinator.LoadModulesAsync(permissions, cancellationToken);
    }

    public Task<OperationResult> SetVpnAutoRestoreEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
        => _moduleCoordinator.SetVpnAutoRestoreEnabledAsync(enabled, cancellationToken);

    public Task<OperationResult> SetModuleEnabledAsync(
        AgnosiaModuleKind module,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        return _moduleCoordinator.SetModuleEnabledAsync(module, enabled, cancellationToken);
    }

    public string GetDeviceInfoString()
    {
        try
        {
            var activity = _activityHostAccessor.GetRequiredHost().CurrentActivity;
            var appVersion = activity.PackageManager?.GetPackageInfo(
                activity.PackageName!, PackageInfoFlags.MatchAll)?.VersionName ?? "?";

            var manufacturer = Build.Manufacturer ?? "?";
            var model = Build.Model ?? "?";
            var brand = Build.Brand ?? "?";
            var device = Build.Device ?? "?";
            var release = Build.VERSION.Release ?? "?";
            var sdk = (int)Build.VERSION.SdkInt;

            return $"Agnosia v{appVersion}\n"
                + $"Device: {manufacturer} {model} ({device})\n"
                + $"Brand: {brand}\n"
                + $"Android: {release} (API {sdk})";
        }
        catch
        {
            return "Agnosia (device info unavailable)";
        }
    }

    public void NotifyManagedProfileProvisioned(Context context, Intent? intent)
    {
        _provisioningCoordinator.NotifyManagedProfileProvisioned(context, intent);
    }

}
