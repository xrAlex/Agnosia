using Agnosia.Android.Api.Storage;
using Agnosia.Models;

namespace Agnosia.Android.Storage;

internal static class AndroidSettingsWrite
{
    // Older releases switched both flags off with the module. That was not an opt-out.
    internal static bool LegacyVpnAutoRestore(Func<string, bool, bool> read) =>
        !read(StorageKeys.DisableVpnBeforeWorkLaunch, false) || read(StorageKeys.EnableVpnAfterWorkFreeze, true);

    internal static readonly IReadOnlyDictionary<string, bool> WorkProfileDefaults = new Dictionary<string, bool>
    {
        [StorageKeys.LoggingEnabled] = true,
        [StorageKeys.DisableVpnBeforeWorkLaunch] = false,
        [StorageKeys.CrossProfileFileShuttleEnabled] = false,
        [StorageKeys.AllowSharingToPersonalProfile] = false,
        [StorageKeys.RiskEngineEnabled] = true
    };

    public static (Dictionary<string, bool> Booleans, Dictionary<string, string> Pending) ForNewWorkProfile(
        Func<string, bool, bool> read)
    {
        // Lockdown reflects a policy applied to a specific profile, not a transferable preference.
        var booleans = new Dictionary<string, bool>();
        if (read(StorageKeys.LockdownEnabled, false)) booleans[StorageKeys.LockdownEnabled] = false;

        var pending = new Dictionary<string, string>();
        foreach (var (name, fallback) in WorkProfileDefaults)
        {
            var value = read(name, fallback);
            if (value != fallback) pending[PendingBooleanSettingsSync.Key(name)] = value ? "true" : "false";
        }

        return (booleans, pending);
    }

    public static (Dictionary<string, bool> Booleans, Dictionary<string, string> Strings) Create(
        AppSettingsSnapshot settings, bool includeModuleSettings, bool loggingChanged, bool sharingChanged = false)
    {
        var booleans = new Dictionary<string, bool>
        {
            [StorageKeys.ShowAllApps] = settings.ShowAllApps,
            [StorageKeys.LoggingEnabled] = settings.LoggingEnabled,
            [StorageKeys.AllowSharingToPersonalProfile] = settings.AllowSharingToPersonalProfile
        };
        var strings = new Dictionary<string, string>
        {
            [StorageKeys.VpnAfterWorkFreezeClient] = settings.VpnAfterWorkFreezeClient.ToString(),
            [StorageKeys.TunguskaAutomationToken] = AndroidSettingsContract.NormalizeTunguskaAutomationToken(settings.TunguskaAutomationToken),
            [StorageKeys.WgTunnelKey] = settings.WgTunnelKey?.Trim() ?? string.Empty,
            [StorageKeys.WgTunnelName] = settings.WgTunnelName?.Trim() ?? string.Empty,
            [StorageKeys.AppTheme] = settings.Theme.ToString(),
            [StorageKeys.CommandTransportPreference] = settings.CommandTransport.ToString()
        };

        if (includeModuleSettings || loggingChanged)
            strings[PendingBooleanSettingsSync.Key(StorageKeys.LoggingEnabled)] = settings.LoggingEnabled ? "true" : "false";
        if (includeModuleSettings || sharingChanged)
            strings[PendingBooleanSettingsSync.Key(StorageKeys.AllowSharingToPersonalProfile)] =
                settings.AllowSharingToPersonalProfile ? "true" : "false";

        // An older dashboard save may finish after a module toggle. Leave both its value and retry intact.
        if (includeModuleSettings)
        {
            booleans[StorageKeys.DisableVpnBeforeWorkLaunch] = settings.DisableVpnBeforeWorkLaunch;
            booleans[StorageKeys.VpnAutoRestoreEnabled] = settings.EnableVpnAfterWorkFreeze;
            booleans[StorageKeys.CrossProfileFileShuttleEnabled] = settings.CrossProfileFileShuttleEnabled;
            strings[PendingBooleanSettingsSync.Key(StorageKeys.DisableVpnBeforeWorkLaunch)] =
                settings.DisableVpnBeforeWorkLaunch ? "true" : "false";
            strings[PendingBooleanSettingsSync.Key(StorageKeys.CrossProfileFileShuttleEnabled)] =
                settings.CrossProfileFileShuttleEnabled ? "true" : "false";
        }

        return (booleans, strings);
    }
}
