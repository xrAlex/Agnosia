using Agnosia.Models;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Storage;

public static class AndroidSettingsStore
{
    private const string LogTag = "AgnosiaSettings";

    public static AppSettingsSnapshot LoadSnapshot(LocalStorageManager storage)
    {
        return new AppSettingsSnapshot(
            storage.GetBoolean(StorageKeys.ShowAllApps),
            storage.GetBoolean(StorageKeys.DisableVpnBeforeWorkLaunch),
            storage.GetBoolean(StorageKeys.CrossProfileFileShuttleEnabled),
            storage.GetBoolean(StorageKeys.LoggingEnabled, true),
            LoadAppTheme(storage),
            storage.VpnAutoRestoreEnabled,
            LoadVpnAfterWorkFreezeClient(storage),
            storage.GetString(StorageKeys.TunguskaAutomationToken) ?? string.Empty,
            LoadCommandTransportPreference(storage),
            storage.GetString(StorageKeys.WgTunnelKey) ?? string.Empty,
            storage.GetString(StorageKeys.WgTunnelName) ?? string.Empty,
            storage.GetBoolean(StorageKeys.AllowSharingToPersonalProfile));
    }

    public static Task<OperationResult> SaveAsync(
        Activity activity,
        AppSettingsSnapshot settings,
        CancellationToken cancellationToken = default) =>
        SaveAsync(activity, settings, includeModuleSettings: true, cancellationToken);

    internal static async Task<OperationResult> SaveAsync(
        Activity activity,
        AppSettingsSnapshot settings,
        bool includeModuleSettings,
        CancellationToken cancellationToken = default)
    {
        AgnosiaRuntime.Initialize(activity);

        var storage = ServiceRegistry.GetRequiredService<LocalStorageManager>();
        var loggingChanged = false;
        var fileShuttleChanged = includeModuleSettings &&
                                 storage.GetBoolean(StorageKeys.CrossProfileFileShuttleEnabled) !=
                                 settings.CrossProfileFileShuttleEnabled;
        var vpnAfterFreezeClientChanged = LoadVpnAfterWorkFreezeClient(storage) != settings.VpnAfterWorkFreezeClient;
        var manager = ServiceRegistry.GetRequiredService<SettingsManager>();
        await PersistAsync(activity, storage, includeModuleSettings ? settings.EnableVpnAfterWorkFreeze : null, () =>
        {
            // Compare and queue under the same lock so an overlapping save cannot leave an older pending value.
            loggingChanged = storage.GetBoolean(StorageKeys.LoggingEnabled, true) != settings.LoggingEnabled;
            var sharingChanged = storage.GetBoolean(StorageKeys.AllowSharingToPersonalProfile) != settings.AllowSharingToPersonalProfile;
            var (booleans, strings) = AndroidSettingsWrite.Create(settings, includeModuleSettings, loggingChanged, sharingChanged);
            storage.SetValues(booleans, strings);
        }, cancellationToken).ConfigureAwait(false);

        if (loggingChanged && !settings.LoggingEnabled) AndroidAppLogArchive.Clear(activity);
        if (fileShuttleChanged) AgnosiaUtilities.ApplyCrossProfileFileShuttleComponentState(activity);

        if (vpnAfterFreezeClientChanged)
            Log.Debug(LogTag, $"VPN after work freeze client changed: client={settings.VpnAfterWorkFreezeClient}.");

        return await manager.RetryPendingAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static Task SaveVpnAutoRestoreAsync(Activity activity, bool enabled, CancellationToken cancellationToken)
    {
        var storage = ServiceRegistry.GetRequiredService<LocalStorageManager>();
        return PersistAsync(activity, storage, enabled, () => storage.SetValues(
            new Dictionary<string, bool> { [StorageKeys.VpnAutoRestoreEnabled] = enabled },
            new Dictionary<string, string>()), cancellationToken);
    }

    private static async Task PersistAsync(Activity activity, LocalStorageManager storage,
        bool? autoRestore, Action save, CancellationToken cancellationToken)
    {
        var manager = ServiceRegistry.GetRequiredService<SettingsManager>();
        // A process death can interrupt cleanup after an opt-out. Never revive that launch on opt-in.
        if (autoRestore == true && !storage.VpnAutoRestoreEnabled)
            await ServiceRegistry.GetRequiredService<VpnRestoreOwnershipCoordinator>()
                .ClearAsync(cancellationToken).ConfigureAwait(false);

        await Task.Run(() => manager.PersistSnapshot(save), cancellationToken).ConfigureAwait(false);
        if (autoRestore != false) return;

        await ServiceRegistry.GetRequiredService<VpnRestoreOwnershipCoordinator>().ClearAsync().ConfigureAwait(false);
        WorkAppFrozenHandler.HideOverlay(activity, LogTag);
    }

    public static AppThemeKind LoadAppTheme(LocalStorageManager storage)
    {
        return AndroidSettingsContract.ParseAppTheme(storage.GetString(StorageKeys.AppTheme));
    }

    public static VpnAutomationClientKind LoadVpnAfterWorkFreezeClient(LocalStorageManager storage)
    {
        return AndroidSettingsContract.ParseVpnAfterWorkFreezeClient(
            storage.GetString(StorageKeys.VpnAfterWorkFreezeClient));
    }

    public static CommandTransportPreference LoadCommandTransportPreference(LocalStorageManager storage)
    {
        return AndroidSettingsContract.ParseCommandTransportPreference(
            storage.GetString(StorageKeys.CommandTransportPreference));
    }
}
