using Agnosia.Models;

namespace Agnosia.Android.Api.Vpn;

public sealed record VpnEnableShortcut(
    VpnAutomationClientKind Kind, string DisplayName, string PackageName, string ActivityClassName)
{
    // Enable-only activities start the selected profile without toggling an existing connection.
    public static IReadOnlyList<VpnEnableShortcut> Clients { get; } = Array.AsReadOnly<VpnEnableShortcut>(
    [
        new(VpnAutomationClientKind.Throne, "Throne", "com.nb4a.throne", "io.nekohasekai.sagernet.ui.QuickEnableShortcut"),
        new(VpnAutomationClientKind.RawlineMobile, "RawlineMobile", "app.rawline.mobile", "app.rawline.mobile.ui.QuickEnableShortcut")
    ]);
}
