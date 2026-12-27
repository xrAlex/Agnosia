namespace Agnosia.Models;

public sealed record AppSettingsSnapshot(
    bool ShowAllApps,
    bool DisableVpnBeforeWorkLaunch,
    bool CrossProfileFileShuttleEnabled,
    bool LoggingEnabled,
    AppThemeKind Theme = AppThemeKind.Dark,
    bool EnableVpnAfterWorkFreeze = true,
    VpnAutomationClientKind VpnAfterWorkFreezeClient = VpnAutomationClientKind.FlClash,
    string TunguskaAutomationToken = "",
    CommandTransportPreference CommandTransport = CommandTransportPreference.Auto,
    string WgTunnelKey = "",
    string WgTunnelName = "",
    bool AllowSharingToPersonalProfile = false)
{
    public static AppSettingsSnapshot Default { get; } = new(false, false, false, true);

    // Do not let generated record formatting include automation credentials in diagnostics.
    public override string ToString() =>
        $"{nameof(AppSettingsSnapshot)} (Theme={Theme}, VPN={VpnAfterWorkFreezeClient}, Restore={EnableVpnAfterWorkFreeze})";
}
