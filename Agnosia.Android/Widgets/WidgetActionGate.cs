namespace Agnosia.Android.Widgets;

// Every widget instance in the personal process shares the same launch/VPN operation.
internal sealed class WidgetActionGate
{
    internal static WidgetActionGate Shared { get; } = new();
    private readonly Lock _sync = new();
    private bool _running;
    private string? _package;
    private long? _lastStart;

    internal bool Freezing
    {
        get { lock (_sync) return _running && _package is null; }
    }

    internal bool IsPending(WidgetApp app)
    {
        lock (_sync) return _running && (_package is null ? app.IsActive : _package == app.PackageName);
    }

    internal bool TryStart(string? package, long nowMilliseconds)
    {
        lock (_sync)
        {
            if (_running || _package == package && _lastStart is { } start && nowMilliseconds - start < 750)
                return false;
            _running = true;
            _package = package;
            _lastStart = nowMilliseconds;
            return true;
        }
    }

    internal void Complete()
    {
        lock (_sync) _running = false;
    }
}
