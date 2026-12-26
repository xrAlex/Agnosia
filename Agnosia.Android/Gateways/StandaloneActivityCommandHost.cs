using System.Collections.Concurrent;
using Agnosia.Android.Activities;
using Agnosia.Models;
using Android.Content;

namespace Agnosia.Android.Gateways;

// Proxy and recovery activities must be able to query the work profile even
// when the main UI is closed. Never replace the dashboard's activity host.
internal sealed class StandaloneActivityCommandHost(Activity activity, Func<CancellationToken> lifetime)
    : IAndroidActivityHost
{
    private readonly ConcurrentDictionary<int, TaskCompletionSource<AndroidActivityResult>> _queries = new();
    private int _nextQueryCode = 8200;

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
        var requestCode = Interlocked.Increment(ref _nextQueryCode);
        var completion = new TaskCompletionSource<AndroidActivityResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime());
        var linkedToken = linked.Token;
        _queries[requestCode] = completion;
        try
        {
            activity.RunOnUiThread(() =>
            {
                try
                {
                    linkedToken.ThrowIfCancellationRequested();
                    beforeStart?.Invoke();
                    activity.StartActivityForResult(intent, requestCode);
                }
                catch (Exception exception) { completion.TrySetException(exception); }
            });
            return await completion.Task.WaitAsync(TimeSpan.FromSeconds(30), linkedToken).ConfigureAwait(false);
        }
        finally { _queries.TryRemove(requestCode, out _); }
    }

    public void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        if (_queries.TryRemove(requestCode, out var completion))
            completion.TrySetResult(new AndroidActivityResult(resultCode, data));
    }
}
