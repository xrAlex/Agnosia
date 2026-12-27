namespace Agnosia.Android.Services;

// UsageEvents timestamps are wall time. Convert once, then use Android's elapsedRealtime
// (including sleep) for the rest of this share, even after a monitor restart.
internal sealed record ShareFreezeDelay(long StartedAtUnixTimeMilliseconds, long DeadlineElapsedRealtimeMilliseconds)
{
    private const long DurationMilliseconds = 60_000;

    public static ShareFreezeDelay? Resolve(
        ShareFreezeDelay? previous, long? observedStart, bool enabled, long enabledSince,
        long nowUnixMilliseconds, long elapsedRealtimeMilliseconds)
    {
        if (!enabled || observedStart is not > 0 || observedStart < enabledSince) return null;
        if (previous?.StartedAtUnixTimeMilliseconds == observedStart) return previous;

        var age = nowUnixMilliseconds - observedStart.Value;
        if (age is < 0 or >= DurationMilliseconds) return null;
        return new(observedStart.Value, elapsedRealtimeMilliseconds + DurationMilliseconds - age);
    }

    public TimeSpan Remaining(long elapsedRealtimeMilliseconds)
    {
        var remaining = DeadlineElapsedRealtimeMilliseconds - elapsedRealtimeMilliseconds;
        return remaining is > 0 and <= DurationMilliseconds ? TimeSpan.FromMilliseconds(remaining) : TimeSpan.Zero;
    }
}
