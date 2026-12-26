using Agnosia.Models;

namespace Agnosia.Android.Vpn;

internal sealed class TransientVpnDisconnect(TimeSpan startTimeout)
{
    public const string StartFailureMessage = "Agnosia не смог запустить временную VPN-службу.";
    private readonly Lock _sync = new();
    private Request? _pending;

    public async Task<OperationResult> RunAsync(Func<string, bool> startService, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Request request;
        var start = false;
        lock (_sync)
        {
            if (_pending is null || _pending.Completion.IsCompleted)
            {
                _pending = new Request();
                start = true;
            }

            request = _pending;
        }

        if (start)
        {
            var dispatched = false;
            try
            {
                dispatched = startService(request.Id);
            }
            finally
            {
                if (!dispatched) FailIfNotStarted(request);
            }
        }

        // A caller can leave, but rollback must wait until the service has closed its VPN interface.
        try
        {
            await request.Completion.WaitAsync(startTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            FailIfNotStarted(request);
        }

        var result = await request.Completion.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    public Request? TryClaim(string? id)
    {
        lock (_sync)
        {
            if (_pending is not { Started: false } request || request.Id != id || request.Completion.IsCompleted)
                return null;

            request.Started = true;
            return request;
        }
    }

    private void FailIfNotStarted(Request request)
    {
        lock (_sync)
        {
            if (!request.Started)
                request.Complete(OperationResult.Failure(StartFailureMessage));
        }
    }

    internal sealed class Request
    {
        private readonly TaskCompletionSource<OperationResult> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _revoked;

        public string Id { get; } = Guid.NewGuid().ToString("N");
        public bool Started { get; set; }
        public Task<OperationResult> Completion => _completion.Task;
        public bool Revoked => _revoked;

        public void Revoke() => _revoked = true;

        public void Complete(OperationResult result) =>
            _completion.TrySetResult(_revoked
                ? OperationResult.Failure("Android отозвал временное VPN-подключение Agnosia.")
                : result);
    }
}
