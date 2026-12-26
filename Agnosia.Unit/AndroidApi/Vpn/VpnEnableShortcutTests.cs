using Agnosia.Android.Api.Vpn;
using Agnosia.Models;
using Xunit;

namespace Agnosia.Unit.AndroidApi.Vpn;

public sealed class VpnEnableShortcutTests
{
    [Theory]
    [InlineData(VpnAutomationClientKind.Throne, "com.nb4a.throne", "io.nekohasekai.sagernet.ui.QuickEnableShortcut")]
    [InlineData(VpnAutomationClientKind.RawlineMobile, "app.rawline.mobile", "app.rawline.mobile.ui.QuickEnableShortcut")]
    public void Client_targets_the_explicit_enable_only_activity(VpnAutomationClientKind kind, string package, string activity)
    {
        var client = Assert.Single(VpnEnableShortcut.Clients, entry => entry.Kind == kind);
        Assert.Equal(package, client.PackageName);
        Assert.Equal(activity, client.ActivityClassName);
    }
}
