using System.Text.Json;
using Agnosia.Models;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Commands;

internal sealed partial class AndroidAppCommandCoordinator(
    AndroidActivityCommandGateway commandRunner,
    AndroidPermissionCoordinator permissionCoordinator,
    AndroidCommandCenter commandCenter,
    VpnRestoreOwnershipCoordinator vpnRestoreOwnershipCoordinator)
{
    private const string LogTag = "AgnosiaTransientVpn";
    private const string ActivityResultLogTag = "AgnosiaActivityResult";
    private static readonly TimeSpan ClonedPackageSettleDelay = TimeSpan.FromSeconds(2);
    private static readonly string[] HiddenShortcutPayloadExtras =
    [
        AndroidCommandContract.ExtraLaunchPackageName,
        AndroidCommandContract.ExtraShortcutTargetActivity,
        AndroidCommandContract.ExtraShortcutLabel,
        AndroidCommandContract.ExtraShortcutIconBase64,
        AndroidCommandContract.ExtraShortcutToken
    ];

    public async Task<OperationResult> CloneAsync(AppSnapshot app, bool forMove, CancellationToken cancellationToken)
    {
        if (app.Profile == ProfileKind.Personal &&
            WorkProfileLaunchPreflight.GetPausedProfileError(commandRunner.CurrentActivity) is { } error)
            return OperationResult.Failure(error);

        OperationResult result;
        var keepVisible = false;
        if (app.IsSystem && app.Profile == ProfileKind.Personal)
        {
            result = await AndroidProfileCommandGateway.EnableSystemAppInWorkProfileAsync(
                commandRunner,
                app.PackageName,
                "Приложение скопировано в рабочий профиль.",
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var intent = CreatePackageIntent(AgnosiaActions.InstallPackage, app);
            // Reuse a work copy only when its version is at least the personal version.
            // Explicit installs and self-updates must await their own installer result.
            intent.PutExtra(AndroidCommandContract.ExtraReuseExistingWorkCopy,
                app.Profile == ProfileKind.Personal && !app.IsSystem);

            if (!app.IsSystem)
            {
                var sourceDirectory = app.SourceDirectory;
                var splitApks = app.SplitApks.ToArray();
                long? sourceVersionCode = null;
                if (app.Profile == ProfileKind.Personal)
                {
                    var sourceResolution = await ResolveInstalledPackageSourceAsync(
                            commandRunner.CurrentActivity.PackageManager,
                            app.PackageName,
                            cancellationToken)
                        .ConfigureAwait(false);
                    sourceVersionCode = sourceResolution.VersionCode;
                    if (sourceResolution.Succeeded)
                    {
                        sourceDirectory = sourceResolution.SourceDirectory;
                        splitApks = sourceResolution.SplitApks;
                    }
                    else
                    {
                        sourceDirectory = null;
                        splitApks = [];
                    }
                }

                intent.PutExtra(AndroidCommandContract.ExtraApk, sourceDirectory);
                intent.PutExtra(AndroidCommandContract.ExtraSplitApks, splitApks);
                if (sourceVersionCode is { } versionCode)
                    intent.PutExtra(AndroidCommandContract.ExtraSourceVersionCode, versionCode);
            }

            var toWork = app.Profile == ProfileKind.Personal;
            var installation = await commandRunner.StartActivityForResultAsync(intent, toWork, cancellationToken)
                .ConfigureAwait(false);
            result = AndroidActivityResultApi.ToPackageOperationResult(installation, toWork
                ? "Приложение скопировано в рабочий профиль."
                : "Приложение скопировано в личный профиль.");
            keepVisible = !forMove && installation.Data?.GetBooleanExtra(
                AndroidCommandContract.ResultWorkCopyWasManuallyVisible, false) == true;
        }

        if (!result.Succeeded || app.Profile != ProfileKind.Personal) return result;

        AndroidKnownWorkPackages.Remember(app.PackageName);
        var keyboard = await ReadPersonalKeyboardAsync(app.PackageName, cancellationToken).ConfigureAwait(false);
        if (keyboard is not null)
            return await PrepareCopiedKeyboardAsync(keyboard.Id, cancellationToken).ConfigureAwait(false);
        if (keepVisible) return result;

        var freezeResult = await HideClonedWorkAppAsync(
            app with
            {
                Profile = ProfileKind.Work,
                IsHidden = false,
                CanLaunch = true,
                IsInstalled = true
            },
            cancellationToken).ConfigureAwait(false);

        return !freezeResult.Succeeded
            ? OperationResult.Failure($"Приложение скопировано, но скрыть его не удалось: {freezeResult.Message}")
            : OperationResult.Success("Приложение скопировано в рабочий профиль.");
    }

    public async Task<OperationResult> UninstallAsync(AppSnapshot app, CancellationToken cancellationToken)
    {
        if (app.Profile == ProfileKind.Work &&
            WorkProfileLaunchPreflight.GetPausedProfileError(commandRunner.CurrentActivity) is { } error)
            return OperationResult.Failure(error);

        OperationResult result;
        if (app.IsSystem && app.Profile == ProfileKind.Work)
        {
            result = await AndroidProfileCommandGateway.HideSystemAppInWorkProfileAsync(
                commandRunner,
                app.PackageName,
                "Приложение удалено из рабочего профиля.",
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var intent = CreatePackageIntent(AgnosiaActions.UninstallPackage, app);

            result = await (app.Profile == ProfileKind.Work
                ? commandRunner.RunPackageOperationAsync(intent, true, cancellationToken,
                    "Приложение удалено из рабочего профиля.")
                : commandRunner.RunPackageOperationAsync(intent, false, cancellationToken,
                    "Приложение удалено из личного профиля."))
                .ConfigureAwait(false);
        }

        if (!result.Succeeded || app.Profile != ProfileKind.Work) return result;

        AndroidKnownWorkPackages.Forget(app.PackageName);

        var shortcutResult = AndroidHiddenShortcutApi.InvalidatePinnedShortcut(
            commandRunner.CurrentActivity,
            app.PackageName);

        return OperationResult.Success($"{result.Message} {shortcutResult.Message}");
    }

    public async Task<OperationResult> VerifyWorkCopyAsync(
        AppSnapshot app,
        CancellationToken cancellationToken)
    {
        if (app.Profile != ProfileKind.Personal)
            return OperationResult.Failure(
                "Проверка рабочей копии доступна только для приложения личного профиля.");

        var keyboard = await ReadPersonalKeyboardAsync(app.PackageName, cancellationToken).ConfigureAwait(false);
        OperationResult verified;
        if (keyboard is not null)
        {
            var check = await RunKeyboardSetupAsync(KeyboardSetup.VerifyMove, keyboard.Id, cancellationToken)
                .ConfigureAwait(false);
            verified = AndroidActivityResultApi.ToVoidOperationResult(check, "Рабочая клавиатура доступна.");
        }
        else
        {
            verified = await VerifyWorkPackageStateAsync(app, cancellationToken).ConfigureAwait(false);
        }
        if (!verified.Succeeded) return verified;

        // The current input method may be absent from Android's list of text keyboards.
        // Re-check after either cross-profile operation, just before allowing removal.
        var personal = await Task.Run(() => AndroidKeyboardApi.Read(commandRunner.CurrentActivity), cancellationToken)
            .ConfigureAwait(false);
        if (personal is null || personal.ForPackage(app.PackageName)?.Id != keyboard?.Id)
            return OperationResult.Failure(
                "Не удалось проверить, какая клавиатура используется. Личная копия сохранена.");
        return personal.IsSelectedPackage(app.PackageName)
            ? OperationResult.Failure(
                "Рабочая копия готова. Личная клавиатура оставлена, потому что сейчас используется для ввода.")
            : verified;
    }

    private async Task<OperationResult> VerifyWorkPackageStateAsync(AppSnapshot app, CancellationToken cancellationToken)
    {
        var envelope = new AndroidCommandEnvelope(
            Guid.NewGuid(),
            AndroidCommandKind.QueryPackageState,
            AndroidCommandTargetProfile.Work,
            AndroidCommandInteractivity.NonInteractive,
            AndroidCommandPriority.UserBlocking,
            TimeSpan.FromSeconds(30),
            JsonSerializer.Serialize(new PackageStateQuery(app.PackageName), CommandJsonContext.Default.PackageStateQuery));
        var result = await commandCenter.ExecuteAsync(envelope, cancellationToken).ConfigureAwait(false);

        return PackageStateResultInterpreter.Interpret(
            result,
            app.PackageName,
            expectedHidden: !app.IsSystem);
    }

    public async Task<OperationResult> SetFrozenAsync(
        AppSnapshot app,
        bool hidden,
        CancellationToken cancellationToken)
    {
        if (hidden && app is { Profile: ProfileKind.Work, IsSystem: true })
            return OperationResult.Success("Системные приложения рабочего профиля не замораживаются Agnosia.");

        ShortcutPreparationResult? shortcutResult = null;
        if (hidden)
        {
            await permissionCoordinator.EnsureUsageStatsAccessRequestedAsync(cancellationToken).ConfigureAwait(false);
            shortcutResult = await PreparePinnedShortcutInParentAsync(app.PackageName, app.IsSystem, cancellationToken)
                .ConfigureAwait(false);
            if (!shortcutResult.Succeeded || !shortcutResult.HideImmediately)
                return new OperationResult(shortcutResult.Succeeded, shortcutResult.Message);
        }

        var (hideResult, keyboardId) = await AndroidProfileCommandGateway.SetPackageHiddenInWorkProfileAsync(
            app.PackageName,
            hidden,
            hidden ? "Приложение скрыто." : "Приложение восстановлено.",
            cancellationToken).ConfigureAwait(false);
        if (keyboardId is not null)
            return await PrepareCopiedKeyboardAsync(keyboardId, cancellationToken).ConfigureAwait(false);
        return hideResult.Succeeded || shortcutResult is null
            ? hideResult
            : OperationResult.Failure(FormatShortcutCreatedButHideFailed(shortcutResult, hideResult.Message));
    }

    private async Task<OperationResult> HideClonedWorkAppAsync(
        AppSnapshot app,
        CancellationToken cancellationToken)
    {
        if (app.IsSystem)
            return OperationResult.Success("Системное приложение включено в рабочем профиле без заморозки.");

        await permissionCoordinator.EnsureUsageStatsAccessRequestedAsync(cancellationToken).ConfigureAwait(false);
        Log.Info(
            ActivityResultLogTag,
            $"Waiting for cloned work package to settle before hidden-shortcut preparation. package={app.PackageName}, delayMs={ClonedPackageSettleDelay.TotalMilliseconds:0}.");
        await Task.Delay(ClonedPackageSettleDelay, cancellationToken).ConfigureAwait(false);

        var shortcutResult = await PreparePinnedShortcutInParentAsync(app.PackageName, app.IsSystem, cancellationToken)
            .ConfigureAwait(false);
        if (!shortcutResult.Succeeded) return new OperationResult(false, shortcutResult.Message);

        var (hideResult, _) = await AndroidProfileCommandGateway.SetPackageHiddenInWorkProfileAsync(
            app.PackageName,
            true,
            "Приложение скрыто.",
            cancellationToken).ConfigureAwait(false);
        return hideResult.Succeeded
            ? hideResult
            : OperationResult.Failure(FormatShortcutCreatedButHideFailed(shortcutResult, hideResult.Message));
    }

    public async Task<OperationResult> ForceFreezeAsync(AppSnapshot app, CancellationToken cancellationToken)
    {
        if (app.Profile != ProfileKind.Work)
            return OperationResult.Failure("Политика устройства может скрывать только приложения рабочего профиля.");

        if (app.IsSystem)
            return OperationResult.Success("Системные приложения рабочего профиля не замораживаются Agnosia.");

        var (result, _) = await AndroidProfileCommandGateway.SetPackageHiddenInWorkProfileAsync(
            app.PackageName,
            true,
            "Приложение скрыто.",
            cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async Task<OperationResult> CreateShortcutAsync(
        AppSnapshot app,
        CancellationToken cancellationToken)
    {
        if (app.Profile != ProfileKind.Work)
            return OperationResult.Failure("Ярлыки доступны только для приложений рабочего профиля.");

        var shortcutResult = await PreparePinnedShortcutInParentAsync(app.PackageName, app.IsSystem, cancellationToken)
            .ConfigureAwait(false);
        if (!shortcutResult.Succeeded) return OperationResult.Failure(shortcutResult.Message);

        return string.IsNullOrWhiteSpace(shortcutResult.PreHideError)
            ? OperationResult.Success(shortcutResult.Message)
            : OperationResult.Failure(FormatShortcutCreatedButHideFailed(
                shortcutResult,
                shortcutResult.PreHideError));
    }

    public async Task<OperationResult> LaunchAsync(AppSnapshot app, CancellationToken cancellationToken)
    {
        var activity = commandRunner.CurrentActivity;
        AgnosiaRuntime.Initialize(activity);

        if (app.Profile == ProfileKind.Personal)
        {
            var launchIntent = activity.PackageManager?.GetLaunchIntentForPackage(app.PackageName);
            if (launchIntent is null)
                return OperationResult.Failure("Android не смог определить, как открыть это приложение.");

            return AndroidIntentApi.TryStartActivity(
                activity,
                launchIntent,
                ActivityResultLogTag,
                "Android не смог открыть это приложение.",
                out var error) 
                ? OperationResult.Success("Открываем приложение.") 
                : OperationResult.Failure(error ?? "Android не смог открыть это приложение.");
        }

        var availability = WorkProfileLaunchPreflight.TryCreateFailure(activity,
            AndroidAppLaunchResult.CommandReceived(app.PackageName, app.Label));
        if (availability is not null) return availability.ToOperationResult();

        var plan = app.IsSystem
            ? WorkAppLaunchPlan.Direct
            : await WorkProfileLaunchPreflight.ReadLaunchPlanAsync(commandCenter, app.PackageName, cancellationToken)
                .ConfigureAwait(false);
        if (!plan.Result.Succeeded) return plan.Result;
        if (!plan.Isolated)
        {
            var launchId = Guid.NewGuid().ToString("N");
            var intent = CreateWorkLaunchIntent(app, launchId, isolated: false);
            var preflight = commandRunner.PreflightWorkLaunch(intent);
            return !preflight.Succeeded
                ? preflight
                : await AndroidWorkLaunchAcknowledgement.SendAndWaitAsync(activity, intent, app.PackageName, launchId,
                    token => commandRunner.DispatchWorkLaunchAsync(intent, token), cancellationToken)
                    .ConfigureAwait(false);
        }

        return await vpnRestoreOwnershipCoordinator.ExecuteLaunchAsync(
                app.PackageName,
                (scope, token) =>
                {
                    var intent = CreateWorkLaunchIntent(app, scope.LaunchId, isolated: true);
                    return WorkLaunchVpnTransaction.ExecuteAsync(
                        _ => Task.FromResult(commandRunner.PreflightWorkLaunch(intent) is { Succeeded: false } failure
                            ? failure : AndroidVpnAutomationApi.CheckRestoreBeforeTakeover(activity)),
                        takeoverToken => EnsurePersonalVpnDisabledBeforeWorkLaunchAsync(scope, takeoverToken),
                        launchToken =>
                        {
                            scope.MarkLaunchDispatched();
                            return AndroidWorkLaunchAcknowledgement.SendAndWaitAsync(activity, intent,
                                app.PackageName, scope.LaunchId,
                                sendToken => commandRunner.DispatchWorkLaunchAsync(intent, sendToken),
                                launchToken);
                        },
                        scope.RollbackAsync,
                        () => scope.AcquiredRestoreObligation,
                        token);
                },
                () => RollbackPersonalVpnAfterFailedWorkLaunchAsync(app.PackageName),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<OperationResult> SetInteractionAccessAsync(
        AppSnapshot app,
        bool enabled,
        CancellationToken cancellationToken)
    {
        if (!enabled && AndroidPackageAccessPolicy.RequiresCrossProfileInteraction(app.PackageName))
            return OperationResult.Success("Для этого приложения контроль доступа всегда отключен политикой Agnosia.");

        var packages = (await AndroidProfileCommandGateway
                .QueryWorkCrossProfilePackagesAsync(commandRunner, cancellationToken)
                .ConfigureAwait(false))
            .ToHashSet(StringComparer.Ordinal);

        if (enabled)
            packages.Add(app.PackageName);
        else
            packages.Remove(app.PackageName);

        return await AndroidProfileCommandGateway.SetCrossProfileInteractionAsync(
            commandRunner,
            packages.ToArray(),
            enabled ? "Межпрофильный обмен включен." : "Межпрофильный обмен отключен.",
            cancellationToken).ConfigureAwait(false);
    }

    public Task<OperationResult> SetLockdownInternetAccessAsync(
        AppSnapshot app,
        bool blocked,
        CancellationToken cancellationToken)
    {
        if (app.Profile != ProfileKind.Work)
            return Task.FromResult(OperationResult.Failure("Lockdown доступен только для приложений рабочего профиля."));

        if (app.IsSystem)
            return Task.FromResult(OperationResult.Failure("Lockdown не применяется к системным приложениям рабочего профиля."));

        return AndroidProfileCommandGateway.SetLockdownInternetAccessAsync(
            commandRunner,
            app.PackageName,
            blocked,
            cancellationToken);
    }

    private Intent CreateWorkLaunchIntent(AppSnapshot app, string? launchId, bool isolated)
    {
        var intent = new Intent(AgnosiaActions.UnfreezeAndLaunch);
        intent.PutExtra(AndroidCommandContract.ExtraLaunchPackageName, app.PackageName);
        intent.PutExtra(AndroidCommandContract.ExtraLaunchDisplayName, app.Label);
        intent.PutExtra(AndroidCommandContract.ExtraIsSystem, app.IsSystem);
        if (!isolated)
        {
            intent.PutExtra(AndroidCommandContract.ExtraLaunchWithoutIsolation, true);
            return intent;
        }
        if (string.IsNullOrWhiteSpace(launchId))
            throw new InvalidOperationException("A VPN restore launch identity is required.");

        intent.PutExtra(
            AndroidCommandContract.ExtraParentFrozenCallback,
            commandRunner.CreateWorkAppFrozenCallbackPendingIntent(app.PackageName, launchId));
        intent.PutExtra(AndroidCommandContract.ExtraCallbackLaunchId, launchId);
        return intent;
    }

    private async Task<WorkLaunchVpnTakeoverResult> EnsurePersonalVpnDisabledBeforeWorkLaunchAsync(
        VpnRestoreLaunchScope scope,
        CancellationToken cancellationToken)
    {
        var activity = commandRunner.CurrentActivity;
        var storage = ServiceRegistry.GetRequiredService<LocalStorageManager>();
        if (scope.HasInheritedRestoreObligation)
        {
            Log.Info(LogTag, "VPN restore ownership inherited from the active work launch.");
            return WorkLaunchVpnTakeoverResult.NotRequired(
                OperationResult.Success("VPN уже отключен предыдущей сессией Agnosia."));
        }

        if (!storage.GetBoolean(StorageKeys.DisableVpnBeforeWorkLaunch))
        {
            Log.Info(LogTag, "Disable-VPN-before-launch is disabled in settings.");
            return WorkLaunchVpnTakeoverResult.NotRequired(OperationResult.Success(string.Empty));
        }

        Log.Info(LogTag, "VPN Guard is enabled for parent launch.");
        if (!await IsVpnActiveAsync(activity, cancellationToken).ConfigureAwait(false))
        {
            Log.Info(LogTag, "No active VPN detected, continuing without the transient VPN service.");
            return WorkLaunchVpnTakeoverResult.NotRequired(OperationResult.Success(string.Empty));
        }

        if (storage.VpnAutoRestoreEnabled) scope.MarkRestoreRequired();

        Intent? prepareIntent;
        try
        {
            prepareIntent = VpnService.Prepare(activity);
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            Log.Warn(LogTag, $"Failed to prepare VPN permission request before parent launch: {exception}");
            return WorkLaunchVpnTakeoverResult.Acquired(
                OperationResult.Failure("Android не смог открыть запрос доступа к VPN."));
        }

        if (prepareIntent is not null)
        {
            var prepareResult = await commandRunner.StartExternalActivityForResultAsync(prepareIntent, cancellationToken)
                .ConfigureAwait(false);

            if (prepareResult.ResultCode != Result.Ok)
                return WorkLaunchVpnTakeoverResult.Acquired(
                    OperationResult.Failure("Android не выдал Agnosia временное управление VPN."));
        }

        activity = commandRunner.CurrentActivity;
        if (!await IsVpnActiveAsync(activity, cancellationToken).ConfigureAwait(false))
        {
            if (scope.AcquiredRestoreObligation) commandRunner.ShowVpnGuardOverlay();
            Log.Debug(LogTag, "Active VPN was cleared while preparing VPN control.");
            return WorkLaunchVpnTakeoverResult.Acquired(OperationResult.Success("VPN отключен."));
        }

        var vpnBaseline = AndroidVpnApi.GetVisibleVpnNetworkHandles(activity);
        Log.Debug(LogTag, "Active VPN detected, starting transient VpnService.");
        var disconnectResult = await TransientVpnDisconnectCoordinator.DisconnectActiveVpnAsync(
            commandRunner,
            cancellationToken).ConfigureAwait(false);
        if (!disconnectResult.Succeeded)
        {
            Log.Warn(LogTag, "Transient VpnService failed to disconnect the active VPN.");
            return WorkLaunchVpnTakeoverResult.Acquired(disconnectResult);
        }

        activity = commandRunner.CurrentActivity;
        if (await IsVpnActiveAsync(activity, vpnBaseline, cancellationToken).ConfigureAwait(false))
            return WorkLaunchVpnTakeoverResult.Acquired(
                OperationResult.Failure(
                    "VPN все еще активен в личном профиле. Сторонний клиент мог сразу подключиться снова."));

        if (scope.AcquiredRestoreObligation) commandRunner.ShowVpnGuardOverlay();
        return WorkLaunchVpnTakeoverResult.Acquired(OperationResult.Success("VPN отключен."));
    }

    private Task<OperationResult> RollbackPersonalVpnAfterFailedWorkLaunchAsync(string packageName)
    {
        return WorkAppFrozenHandler.RollbackFailedWorkLaunchAsync(
            commandRunner.CurrentActivity,
            $"ui_launch_rollback:{packageName}",
            LogTag);
    }

    private async Task<ShortcutPreparationResult> PreparePinnedShortcutInParentAsync(
        string packageName,
        bool isSystem,
        CancellationToken cancellationToken)
    {
        var prepareIntent = new Intent(AgnosiaActions.PrepareHiddenShortcut);
        prepareIntent.PutExtra(AndroidCommandContract.ExtraPackage, packageName);
        prepareIntent.PutExtra(AndroidCommandContract.ExtraIsSystem, isSystem);

        var prepareResult = await commandRunner.StartActivityForResultAsync(prepareIntent, true, cancellationToken)
            .ConfigureAwait(false);
        if (prepareResult.ResultCode != Result.Ok || prepareResult.Data is null)
        {
            var error = prepareResult.Data?.GetStringExtra(AndroidCommandContract.ResultError);
            return ShortcutPreparationResult.Failure(string.IsNullOrWhiteSpace(error)
                ? "Android не смог подготовить данные ярлыка для скрытого приложения."
                : error);
        }

        var preHideSucceeded = prepareResult.Data.HasExtra(AndroidCommandContract.ResultPreHideSucceeded)
                               && prepareResult.Data.GetBooleanExtra(
                                   AndroidCommandContract.ResultPreHideSucceeded,
                                   false);
        var preHideError = prepareResult.Data.GetStringExtra(AndroidCommandContract.ResultError);
        if (!preHideSucceeded)
            return ShortcutPreparationResult.Failure(string.IsNullOrWhiteSpace(preHideError)
                ? $"Android не подтвердил скрытие {packageName} перед созданием ярлыка."
                : preHideError);

        var createIntent = new Intent(AgnosiaActions.CreateHiddenShortcut);
        foreach (var extraName in HiddenShortcutPayloadExtras)
            CopyExtraIfPresent(prepareResult.Data, createIntent, extraName);
        createIntent.PutExtra(
            AndroidCommandContract.ExtraIsSystem,
            prepareResult.Data.GetBooleanExtra(AndroidCommandContract.ExtraIsSystem, false));

        var createResult = await commandRunner.StartActivityForResultAsync(createIntent, false, cancellationToken)
            .ConfigureAwait(false);
        if (createResult.ResultCode != Result.Ok)
        {
            var error = createResult.Data?.GetStringExtra(AndroidCommandContract.ResultError);
            return ShortcutPreparationResult.Failure(string.IsNullOrWhiteSpace(error)
                ? "Лаунчер отклонил создание ярлыка скрытого приложения."
                : error);
        }

        return new ShortcutPreparationResult(
            true,
            createResult.Data?.GetBooleanExtra(AndroidCommandContract.ResultHideImmediately, false) == true,
            createResult.Data?.GetStringExtra(AndroidCommandContract.ResultMessage)
            ?? "Подготовка ярлыка завершена.");
    }

    private static Intent CreatePackageIntent(string action, AppSnapshot app)
    {
        var intent = new Intent(action);
        intent.PutExtra(AndroidCommandContract.ExtraPackage, app.PackageName);
        intent.PutExtra(AndroidCommandContract.ExtraIsSystem, app.IsSystem);
        return intent;
    }

    private static Task<PackageSourceResolution> ResolveInstalledPackageSourceAsync(
        PackageManager? packageManager,
        string packageName,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourceAvailable = AndroidPackageApi.TryResolveInstalledPackageSource(
                packageManager,
                packageName,
                out var sourceDirectory,
                out var splitApks);

            long? versionCode = null;
            try
            {
                versionCode = packageManager?.GetPackageInfo(packageName, PackageInfoFlags.MatchDisabledComponents)
                    ?.LongVersionCode;
            }
            catch (Exception exception) when (exception is PackageManager.NameNotFoundException
                                              || AndroidRecoverableException.IsMatch(exception))
            {
                Log.Warn(ActivityResultLogTag,
                    $"Could not read personal package version before copying. package={packageName}, error={exception.GetType().Name}.");
            }

            return new PackageSourceResolution(sourceAvailable, sourceDirectory, splitApks, versionCode);
        }, cancellationToken);
    }

    private static Task<bool> IsVpnActiveAsync(Context context, CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return PersonalVpnPresence.IsActive(context);
        }, cancellationToken);
    }

    private static Task<bool> IsVpnActiveAsync(
        Context context,
        IReadOnlySet<long> ignoredVpnNetworkHandles,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return AndroidVpnApi.IsVpnActive(context, ignoredVpnNetworkHandles);
        }, cancellationToken);
    }

    private static void CopyExtraIfPresent(Intent source, Intent target, string extraName)
    {
        var value = source.GetStringExtra(extraName);
        if (!string.IsNullOrWhiteSpace(value)) target.PutExtra(extraName, value);
    }

    private static string FormatShortcutCreatedButHideFailed(
        ShortcutPreparationResult shortcutResult,
        string hideError)
    {
        return $"{shortcutResult.Message} Но Android не смог скрыть приложение: {hideError}";
    }

    private sealed record ShortcutPreparationResult(
        bool Succeeded,
        bool HideImmediately,
        string Message,
        string? PreHideError = null)
    {
        public static ShortcutPreparationResult Failure(string message)
        {
            return new ShortcutPreparationResult(false, false, message);
        }
    }

    private sealed record PackageSourceResolution(
        bool Succeeded,
        string? SourceDirectory,
        string[] SplitApks,
        long? VersionCode);
}
