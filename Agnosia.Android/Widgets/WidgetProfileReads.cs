namespace Agnosia.Android.Widgets;

// AppWidgetCatalog serializes updates. A profile stop must be able to interrupt
// its one in-flight read before joining the same queue. Never cancel a mutation.
internal sealed class WidgetProfileReads
{
    private readonly Lock _sync = new();
    private CancellationTokenSource? _active;
    private long _serial;
    private int _version;
    private long _availableSerial;

    internal int Version { get { lock (_sync) return _version; } }

    internal void ProfileChanged(long serial, bool paused)
    {
        lock (_sync)
        {
            // Android can deliver an old "unavailable" signal after the profile resumes.
            _availableSerial = paused ? -1 : serial;
            _version++;
            if (_availableSerial != _serial) _ = _active?.CancelAsync();
        }
    }

    internal async Task<T> RunAsync<T>(int version, long serial, Func<CancellationToken, Task<T>> read, CancellationToken token)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        lock (_sync)
        {
            // A stop can arrive during rendering or between catalog and icon reads.
            if (version != _version && serial != _availableSerial) throw new OperationCanceledException();
            _serial = serial;
            _active = source;
        }
        try
        {
            var result = await read(source.Token).ConfigureAwait(false);
            source.Token.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            lock (_sync) _active = null;
        }
    }
}
