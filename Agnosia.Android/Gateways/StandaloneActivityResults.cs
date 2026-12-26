using System.Collections.Concurrent;

namespace Agnosia.Android.Gateways;

// Android can return a result after a single-task activity has received another launch.
internal sealed class StandaloneActivityResults<T>
{
    private static int _nextCode = 8200;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<T>> _pending = new();

    public async Task<T> StartAsync(Action<Action> dispatch, Action<int> start,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var code = Interlocked.Increment(ref _nextCode);
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[code] = completion;
        try
        {
            dispatch(() =>
            {
                if (cancellationToken.IsCancellationRequested || !_pending.ContainsKey(code)) return;
                try { start(code); }
                catch (Exception exception) { completion.TrySetException(exception); }
            });
            return await completion.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        finally { _pending.TryRemove(code, out _); }
    }

    public void Complete(int code, T result)
    {
        if (_pending.TryRemove(code, out var completion))
            completion.TrySetResult(result);
    }
}
