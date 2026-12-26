using Agnosia.Android.Api.Vpn;
using Xunit;

namespace Agnosia.Unit.AndroidApi.Vpn;

public sealed class WgTunnelAutomationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void Missing_key_never_dispatches_a_partial_command(string? key)
    {
        var extras = new Dictionary<string, string>();
        Assert.False(WgTunnelAutomation.TryAddStartExtras(key, "home", extras.Add));
        Assert.Empty(extras);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(" ", null)]
    [InlineData(" Office VPN ", "Office VPN")]
    public void Start_uses_the_exported_receiver_and_only_includes_an_explicit_tunnel_when_set(string? name, string? expected)
    {
        Assert.Equal("com.zaneschepke.wireguardautotunnel.START_TUNNEL", WgTunnelAutomation.StartAction);
        Assert.Equal("com.zaneschepke.wireguardautotunnel.core.broadcast.RemoteControlReceiver", WgTunnelAutomation.Receiver);
        var extras = new Dictionary<string, string>();
        Assert.True(WgTunnelAutomation.TryAddStartExtras(" remote-key ", name, extras.Add));
        Assert.Equal("remote-key", extras["key"]);
        Assert.Equal(expected, extras.GetValueOrDefault("tunnelName"));
        Assert.Equal(expected is null ? 1 : 2, extras.Count);
    }
}
