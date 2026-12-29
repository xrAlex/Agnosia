using Agnosia.Android.Activities;
using Agnosia.Models;
using Android.Content;

namespace Agnosia.Android.Gateways;

// Widget and recovery activities must be able to query the work profile even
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

    public async Task<AndroidActivityResult> StartForResultAsync(Intent intent, CancellationToken token,
        Action? beforeStart)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime());
        return await _results.StartAsync(activity.RunOnUiThread, requestCode =>
        {
            beforeStart?.Invoke();
            activity.StartActivityForResult(intent, requestCode);
        }, TimeSpan.FromSeconds(30), linked.Token).ConfigureAwait(false);
    }

    public void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        _results.Complete(requestCode, new AndroidActivityResult(resultCode, data));
    }
}
