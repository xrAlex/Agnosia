using Agnosia.Services;

namespace Agnosia.Android.Services;

// Owned by one monitor loop. A cancelled loop may still be inside QueryEvents when its replacement starts.
internal sealed class HiddenAppUsageSession(string packageName, DateTimeOffset startedAt)
{
    private static readonly TimeSpan Lookback = TimeSpan.FromMinutes(10);
    private readonly HiddenAppUsageObservationReducer _reducer = new(packageName, startedAt);
    private long _nextQueryBegin = startedAt.AddSeconds(-2).ToUnixTimeMilliseconds();

    public DateTimeOffset StartedAt { get; } = startedAt;
    public SessionObservation? LastObservation { get; private set; }
    public bool WarningLogged { get; set; }
#if DEBUG
    public DateTimeOffset LastDiagnosticAt { get; set; }
#endif

    public long GetQueryBegin(DateTimeOffset now) =>
        Math.Max(_nextQueryBegin, now.Subtract(Lookback).ToUnixTimeMilliseconds());

    public SessionObservation Observe(IReadOnlyList<HiddenAppUsageEvent> items, DateTimeOffset now)
    {
        var result = _reducer.Reduce(items);
        var latest = items.Count == 0 ? 0 : items.Max(item => item.Timestamp);
        _nextQueryBegin = Math.Max(GetQueryBegin(now),
            latest > 0 ? latest - 1 : now.AddSeconds(-1).ToUnixTimeMilliseconds());
        LastObservation = result;
        return result;
    }
}
