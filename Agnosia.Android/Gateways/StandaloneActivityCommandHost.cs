using Agnosia.Android.Activities;
using Agnosia.Models;
using Android.Content;

namespace Agnosia.Android.Gateways;

// Proxy and recovery activities must be able to query the work profile even
// when the main UI is closed. Never replace the dashboard's activity host.
internal sealed class StandaloneActivityCommandHost(Activity activity, Func<CancellationToken> lifetime)
    : IAndroidActivityHost
{
    private readonly StandaloneActivityResults<AndroidActivityResult> _results = new();

    public Activity CurrentActivity => activity;
    public Type CommandActivityType => typeof(DummyActivity);
    public Type AdminReceiverType => typeof(Receivers.AgnosiaDeviceAdminReceiver);
    public Type WorkAppFrozenReceiverType => typeof(Receivers.WorkAppFrozenReceiver);
    public Task<OperationResult> DisconnectPreparedVpnAsync(CancellationToken token) =>
        TransientVpnDisconnectService.DisconnectPreparedVpnAsync(activity, token);
    public void ShowVpnGuardOverlay() => OverlayVpnService.ShowOverlay(activity);
    public void HideVpnGuardOverlay() => OverlayVpnService.HideOverlay(activity);

    public Task<AndroidActivityResult> StartForResultAsync(Intent intent, CancellationToken token,
        Action? beforeStart) => StartAsync(intent, token, beforeStart, TimeSpan.FromSeconds(30));

    public Task<AndroidActivityResult> RequestConsentAsync(Intent intent, CancellationToken token) =>
        StartAsync(intent, token, null, Timeout.InfiniteTimeSpan);

    private async Task<AndroidActivityResult> StartAsync(Intent intent, CancellationToken token,
        Action? beforeStart, TimeSpan timeout)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime());
        return await _results.StartAsync(activity.RunOnUiThread, requestCode =>
        {
            beforeStart?.Invoke();
            activity.StartActivityForResult(intent, requestCode);
        }, timeout, linked.Token).ConfigureAwait(false);
    }

    public void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        _results.Complete(requestCode, new AndroidActivityResult(resultCode, data));
    }
}
