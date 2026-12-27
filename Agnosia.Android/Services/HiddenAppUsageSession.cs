using Agnosia.Services;

namespace Agnosia.Android.Services;

// Owned by one monitor loop. A cancelled loop may still be inside QueryEvents when its replacement starts.
internal sealed class HiddenAppUsageSession(
    string packageName, DateTimeOffset startedAt, DateTimeOffset? profileStoppedAt = null,
    long? restoredShareStartedAt = null, bool hasSystemIntentResolver = false, Func<string, bool>? isSystemPackage = null,
    Func<string, string, bool>? isDocumentPicker = null)
{
    private static readonly TimeSpan Lookback = TimeSpan.FromMinutes(10);
    private readonly HiddenAppUsageObservationReducer _reducer =
        new(packageName, startedAt, restoredShareStartedAt, hasSystemIntentResolver, isSystemPackage, isDocumentPicker);
    private DateTimeOffset? _firstObservationAfterStop;
    private long _nextQueryBegin = startedAt.AddSeconds(-2).ToUnixTimeMilliseconds();

    public DateTimeOffset StartedAt { get; } = startedAt;
    public long? ShareStartedAtUnixTimeMilliseconds =>
        _reducer.ShareStartedAtUnixTimeMilliseconds is { } share && share >= StartedAt.ToUnixTimeMilliseconds()
        && (profileStoppedAt is null || share > profileStoppedAt.Value.ToUnixTimeMilliseconds()) ? share : null;
    public SessionObservation? LastObservation { get; private set; }
    public bool WarningLogged { get; set; }
#if DEBUG
    public DateTimeOffset LastDiagnosticAt { get; set; }
#endif

    public long GetQueryBegin(DateTimeOffset now) =>
        Math.Max(_nextQueryBegin, now.Subtract(Lookback).ToUnixTimeMilliseconds());

    public SessionObservation ApplyShareTiming(SessionObservation observation, ShareFreezeDelay? delay)
    {
        if (delay is null || delay.StartedAtUnixTimeMilliseconds != ShareStartedAtUnixTimeMilliseconds
            || !observation.ConfirmedInactive || observation.InactiveSince is not { } since
            || _reducer.FirstStopAfterPause is not { } stopped || stopped >= since.ToUnixTimeMilliseconds())
            return observation;

        return observation with { InactiveSince = DateTimeOffset.FromUnixTimeMilliseconds(stopped) };
    }

    public SessionObservation Observe(IReadOnlyList<HiddenAppUsageEvent> items, DateTimeOffset now)
    {
        var result = _reducer.Reduce(items);
        var latest = items.Count == 0 ? 0 : items.Max(item => item.Timestamp);
        _nextQueryBegin = Math.Max(GetQueryBegin(now),
            latest > 0 ? latest - 1 : now.AddSeconds(-1).ToUnixTimeMilliseconds());

        // After a long pause the target may have left the query window entirely. Allow a full
        // inactivity interval for a delayed RESUMED event before relying on the profile stop alone.
        if (profileStoppedAt is { } stop && stop > StartedAt && stop <= now
            && !_reducer.HasTargetTransitionSince(stop))
        {
            _firstObservationAfterStop ??= now;
            // Include late events from before service startup, still capped by GetQueryBegin.
            _nextQueryBegin = stop.ToUnixTimeMilliseconds();
            result = new(false, null, true, _firstObservationAfterStop, result.SawTargetForeground, false);
        }

        LastObservation = result;
        return result;
    }
}
