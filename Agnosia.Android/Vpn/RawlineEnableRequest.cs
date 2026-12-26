using Agnosia.Models;

namespace Agnosia.Android.Vpn;

internal static class RawlineEnableRequest
{
    internal const string AwaitingVpn =
        "VPN не обнаружен. Подтвердите запрос RawlineMobile или подключите VPN вручную. Можно также выключить восстановление в VPN Guard.";

    // Rawline does not report whether the user cancelled its authorization dialog.
    // A recovery alarm or activity resume may check for a VPN, but must not ask again.
    public static OperationResult SendOnce(
        VpnRestoreOwnershipState state, string? requestedLaunchId,
        Func<OperationResult> send, Action<string?> remember)
    {
        var launchId = (state.PendingOwner ?? state.ActiveOwner)?.LaunchId
                       ?? (state.AcceptLegacyCallback ? "legacy" : null);
        if (!state.RestoreRequired || launchId is null)
            return OperationResult.Failure("Нет текущего сеанса для восстановления RawlineMobile.");
        if (requestedLaunchId == launchId)
            return OperationResult.Failure(AwaitingVpn);

        // Android can reclaim the caller as soon as the client's activity takes focus.
        // Only a definite dispatch failure makes it safe to release the reservation.
        remember(launchId);
        var result = send();
        if (!result.Succeeded) remember(requestedLaunchId);
        return result;
    }
}
