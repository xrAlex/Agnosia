namespace Agnosia.Android.Api.Vpn;

public static class WgTunnelAutomation
{
    public const string Package = "com.zaneschepke.wireguardautotunnel";
    public const string Receiver = Package + ".core.broadcast.RemoteControlReceiver";
    public const string StartAction = Package + ".START_TUNNEL";
    public const string MissingKey = "Укажите ключ удалённого управления WG Tunnel в настройках VPN Guard.";

    // Only the explicitly addressed WG Tunnel receiver should get these values.
    public static bool TryAddStartExtras(string? key, string? tunnelName, Action<string, string> putExtra)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        putExtra("key", key.Trim());
        if (!string.IsNullOrWhiteSpace(tunnelName)) putExtra("tunnelName", tunnelName.Trim());
        return true;
    }
}
