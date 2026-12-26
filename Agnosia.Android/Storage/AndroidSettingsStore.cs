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
            storage.GetBoolean(StorageKeys.EnableVpnAfterWorkFreeze),
            LoadVpnAfterWorkFreezeClient(storage),
            storage.GetString(StorageKeys.TunguskaAutomationToken) ?? string.Empty,
            LoadCommandTransportPreference(storage));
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
        await Task.Run(() => manager.PersistSnapshot(() =>
        {
            // Compare and queue under the same lock so an overlapping save cannot leave an older pending value.
            loggingChanged = storage.GetBoolean(StorageKeys.LoggingEnabled, true) != settings.LoggingEnabled;
            var (booleans, strings) = AndroidSettingsWrite.Create(settings, includeModuleSettings, loggingChanged);
            storage.SetValues(booleans, strings);
        }), cancellationToken).ConfigureAwait(false);

        if (loggingChanged && !settings.LoggingEnabled) AndroidAppLogArchive.Clear(activity);
        if (fileShuttleChanged) AgnosiaUtilities.ApplyCrossProfileFileShuttleComponentState(activity);

        if (vpnAfterFreezeClientChanged)
            Log.Debug(LogTag, $"VPN after work freeze client changed: client={settings.VpnAfterWorkFreezeClient}.");

        return await manager.RetryPendingAsync(cancellationToken).ConfigureAwait(false);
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
