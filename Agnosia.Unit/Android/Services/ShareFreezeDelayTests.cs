using Agnosia.Android.Services;
using Xunit;

namespace Agnosia.Unit.Android.Services;

public sealed class ShareFreezeDelayTests
{
    [Fact]
    public void Discovery_latency_counts_towards_the_minute_and_wall_clock_changes_cannot_extend_it()
    {
        var delay = ShareFreezeDelay.Resolve(null, 100_000, true, 99_000, 102_500, 7_500);
        Assert.NotNull(delay);
        Assert.Equal(TimeSpan.FromMilliseconds(57_500), delay.Remaining(7_500));
        var restored = ShareFreezeDelay.Resolve(delay, 100_000, true, 99_000, 90_000, 64_000);
        Assert.Same(delay, restored);
        Assert.Equal(TimeSpan.FromSeconds(1), delay.Remaining(64_000));
        Assert.Equal(TimeSpan.Zero, delay.Remaining(65_000));
        Assert.Same(delay, ShareFreezeDelay.Resolve(delay, 100_000, true, 99_000, 102_500, 65_500));
        Assert.Equal(TimeSpan.Zero, delay.Remaining(65_500));
        Assert.Equal(TimeSpan.Zero, delay.Remaining(0));
    }

    [Fact]
    public void Disabling_reenabling_or_returning_to_source_discards_the_delay()
    {
        var delay = new ShareFreezeDelay(100_000, 65_000);
        Assert.Null(ShareFreezeDelay.Resolve(delay, 100_000, false, 0, 111_000, 16_000));
        Assert.Null(ShareFreezeDelay.Resolve(delay, 100_000, true, 110_000, 111_000, 16_000));
        Assert.Null(ShareFreezeDelay.Resolve(delay, null, true, 0, 111_000, 16_000));
        Assert.Null(ShareFreezeDelay.Resolve(null, 100_000, true, 110_000, 111_000, 16_000));
        Assert.Null(ShareFreezeDelay.Resolve(null, 100_000, true, 0, 160_000, 65_000));
        Assert.Null(ShareFreezeDelay.Resolve(null, 100_000, true, 0, 99_999, 4_999));
        Assert.Equal(new ShareFreezeDelay(111_000, 76_000),
            ShareFreezeDelay.Resolve(delay, 111_000, true, 110_000, 111_000, 16_000));
    }
}
