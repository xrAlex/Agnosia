using Agnosia.Models;
using Android.Content;
using Android.Net;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Permissions;

internal sealed class AndroidPermissionCoordinator(
    AndroidActivityCommandGateway commandRunner,
    Func<CancellationToken, Task<OperationResult>> startProvisioningAsync)
{
    public async Task<IReadOnlyList<PermissionSnapshot>> LoadPermissionsAsync(CancellationToken cancellationToken)
    {
        var activity = commandRunner.CurrentActivity;
        AgnosiaRuntime.Initialize(activity);

        var (profileDiagnostics, hasSetup, notificationPermissionGranted, vpnControlGranted, personalAllFilesGranted, overlayPermissionGranted) = await ReadPermissionLocalStateAsync(activity, cancellationToken).ConfigureAwait(false);
        var hasWorkProfileTarget = profileDiagnostics.CommandTargetResolvable;
        var ownerCheck = hasWorkProfileTarget && profileDiagnostics.QuietModeEnabled != true
            ? await AndroidProfileCommandGateway.CheckWorkProfileOwnerAsync(commandRunner, cancellationToken)
                .ConfigureAwait(false)
            : null;
        if (ownerCheck?.Kind == WorkProfileOwnerCheckKind.Unreachable)
            throw new InvalidOperationException("Рабочий профиль временно не ответил на запрос разрешений.");

        var workProfileAvailable = hasWorkProfileTarget
                                   && profileDiagnostics.QuietModeEnabled != true
                                   && ownerCheck?.Kind == WorkProfileOwnerCheckKind.AppIsProfileOwner;
        var workPermissions = workProfileAvailable
            ? await AndroidProfileCommandGateway.QueryWorkPermissionsAsync(commandRunner, cancellationToken)
                .ConfigureAwait(false)
            : WorkProfilePermissionQueryResult.Empty;

        return
        [
            PermissionCatalog.CreateWorkProfileSnapshot(hasSetup, workProfileAvailable),
            PermissionCatalog.CreateSnapshot(
                PermissionKind.Notifications,
                notificationPermissionGranted,
                OperatingSystem.IsAndroidVersionAtLeast(33)),
            PermissionCatalog.CreateSnapshot(
                PermissionKind.VpnControl,
                vpnControlGranted,
                true),
            PermissionCatalog.CreateSnapshot(
                PermissionKind.PackageInstall,
                workPermissions.PackageInstallAccess,
                workProfileAvailable),
            PermissionCatalog.CreateSnapshot(
                PermissionKind.PersonalAllFiles,
                personalAllFilesGranted,
                true),
            PermissionCatalog.CreateSnapshot(
                PermissionKind.WorkAllFiles,
                workPermissions.AllFilesAccess,
                workProfileAvailable),
            PermissionCatalog.CreateSnapshot(
                PermissionKind.UsageStats,
                workPermissions.UsageStatsAccess,
                workProfileAvailable),
            PermissionCatalog.CreateSnapshot(
                PermissionKind.Overlay,
                overlayPermissionGranted,
                true)
        ];
    }

    public async Task<OperationResult> RequestPermissionAsync(
        PermissionKind permission,
        CancellationToken cancellationToken)
    {
        var activity = commandRunner.CurrentActivity;
        AgnosiaRuntime.Initialize(activity);

        return permission switch
        {
            PermissionKind.WorkProfile => await startProvisioningAsync(cancellationToken).ConfigureAwait(false),
            PermissionKind.UsageStats => await RequestUsageStatsAccessAsync(cancellationToken).ConfigureAwait(false),
            PermissionKind.Notifications => AndroidPermissionApi.RequestNotificationPermission(activity),
            PermissionKind.VpnControl => await RequestVpnControlAsync(cancellationToken).ConfigureAwait(false),
            PermissionKind.PackageInstall => await RequestPackageInstallAccessAsync(cancellationToken).ConfigureAwait(false),
            PermissionKind.PersonalAllFiles => AndroidPermissionApi.OpenAllFilesAccessSettings(activity),
            PermissionKind.WorkAllFiles => await RequestAllFilesAccessAsync(cancellationToken).ConfigureAwait(false),
            PermissionKind.Overlay => AndroidPermissionApi.OpenOverlaySettings(activity),
            _ => OperationResult.Failure("Неизвестное разрешение.")
        };
    }

    public async Task EnsureUsageStatsAccessRequestedAsync(CancellationToken cancellationToken)
    {
        var storage = ServiceRegistry.GetRequiredService<LocalStorageManager>();
        if (storage.GetBoolean(StorageKeys.UsageStatsAccessPrompted)) return;

        if (await AndroidProfileCommandGateway.QueryWorkUsageStatsAccessAsync(commandRunner, cancellationToken)
                .ConfigureAwait(false))
        {
            storage.SetBoolean(StorageKeys.UsageStatsAccessPrompted, true);
            return;
        }

        var requestResult = await RequestUsageStatsAccessAsync(cancellationToken).ConfigureAwait(false);
        if (requestResult.Succeeded) storage.SetBoolean(StorageKeys.UsageStatsAccessPrompted, true);
    }

    private async Task<OperationResult> RequestUsageStatsAccessAsync(CancellationToken cancellationToken)
    {
        var result = await RunWorkProfilePermissionRequestAsync(
                AgnosiaActions.RequestUsageStatsAccess,
                cancellationToken,
                "Откройте Agnosia в списке и включите доступ к истории использования.")
            .ConfigureAwait(false);
        if (result.Succeeded) ServiceRegistry.GetRequiredService<LocalStorageManager>().SetBoolean(StorageKeys.UsageStatsAccessPrompted, true);

        return result;
    }

    private async Task<OperationResult> RequestVpnControlAsync(CancellationToken cancellationToken)
    {
        var activity = commandRunner.CurrentActivity;
        Intent? prepareIntent;
        try
        {
            prepareIntent = VpnService.Prepare(activity);
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            Log.Warn("AgnosiaPermissions", $"Failed to prepare VPN permission request: {exception}");
            return OperationResult.Failure("Android не смог открыть запрос доступа к VPN.");
        }

        if (prepareIntent is null)
        {
            return OperationResult.Success("VPN-доступ уже подготовлен.");
        }

        var result = await commandRunner.StartExternalActivityForResultAsync(prepareIntent, cancellationToken)
            .ConfigureAwait(false);
        var error = AndroidActivityResultApi.ExtractError(result);
        if (!string.IsNullOrWhiteSpace(error))
        {
            return OperationResult.Failure(error);
        }

        var prepared = result.ResultCode == Result.Ok;

        return prepared
            ? OperationResult.Success("VPN-доступ подготовлен.")
            : OperationResult.Failure("Android не выдал доступ к VPN.");
    }

    private Task<OperationResult> RequestPackageInstallAccessAsync(CancellationToken cancellationToken)
    {
        return RunWorkProfilePermissionRequestAsync(
            AgnosiaActions.RequestPackageInstallAccess,
            cancellationToken,
            "Включите установку APK из Agnosia в рабочем профиле.");
    }

    private Task<OperationResult> RequestAllFilesAccessAsync(CancellationToken cancellationToken)
    {
        return RunWorkProfilePermissionRequestAsync(
            AgnosiaActions.RequestAllFilesAccess,
            cancellationToken,
            "Включите доступ ко всем файлам для Agnosia в рабочем профиле.");
    }

    private Task<OperationResult> RunWorkProfilePermissionRequestAsync(
        string action,
        CancellationToken cancellationToken,
        string successMessage)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The user may pause work apps while a permission dialog is still open.
        if (WorkProfileLaunchPreflight.GetPausedProfileError(commandRunner.CurrentActivity) is { } error)
            return Task.FromResult(OperationResult.Failure(error));

        return commandRunner.RunVoidOperationAsync(
            new Intent(action),
            true,
            cancellationToken,
            successMessage);
    }

    private static Task<PermissionLocalState> ReadPermissionLocalStateAsync(
        Activity activity,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var profileDiagnostics = AndroidWorkProfileDiagnosticsReader.Read(activity);
            var hasWorkProfileTarget = profileDiagnostics.CommandTargetResolvable;
            var hasSetup = ServiceRegistry.GetRequiredService<LocalStorageManager>().GetBoolean(StorageKeys.HasSetup)
                           || hasWorkProfileTarget
                           || profileDiagnostics.ManagedProfileExists;
            return new PermissionLocalState(
                profileDiagnostics,
                hasSetup,
                AndroidPermissionApi.HasNotificationPermission(activity),
                AndroidPermissionApi.HasVpnControlPermission(activity),
                AndroidPermissionApi.HasAllFilesAccess(activity),
                AndroidPermissionApi.HasOverlayPermission(activity));
        }, cancellationToken);
    }

    public async Task<OperationResult> OpenAppDetailsSettingsAsync(ProfileKind profile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var activity = commandRunner.CurrentActivity;
        AgnosiaRuntime.Initialize(activity);
        if (profile == ProfileKind.Work)
        {
            if (WorkProfileLaunchPreflight.GetPausedProfileError(activity) is { } error)
                return OperationResult.Failure(error);

            // Use the existing permission route so previously provisioned profiles
            // do not need new cross-profile intent filters after an app update.
            var intent = new Intent(AgnosiaActions.RequestUsageStatsAccess);
            intent.PutExtra(AndroidCommandContract.ExtraOpenAppDetailsSettings, true);
            var result = await commandRunner.RunVoidOperationAsync(
                intent, true, cancellationToken,
                "Открыты настройки Agnosia в рабочем профиле. После изменения вернитесь и повторите выдачу разрешения.")
                .ConfigureAwait(false);
            return result.Succeeded ? result : OperationResult.Failure(
                $"{result.Message} Откройте вручную: Настройки → Приложения → Рабочий профиль → Agnosia → ⋮ → Разрешить доступ к настройкам. Если рабочий профиль выключен, сначала включите его.");
        }

        if (profile != ProfileKind.Personal)
            return OperationResult.Failure("Неизвестный профиль приложения.");

        return AndroidPermissionApi.OpenAppDetailsSettings(activity);
    }

    private sealed record PermissionLocalState(
        WorkProfileDiagnostics ProfileDiagnostics,
        bool HasSetup,
        bool NotificationPermissionGranted,
        bool VpnControlGranted,
        bool PersonalAllFilesGranted,
        bool OverlayPermissionGranted);
}
