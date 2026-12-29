using Agnosia.Android.Widgets;
using Xunit;

namespace Agnosia.Unit.Android.Widgets;

public sealed class WidgetProfileReadsTests
{
    [Theory]
    [InlineData(10, true)]
    [InlineData(-1, false)]
    [InlineData(12, false)]
    public async Task Pause_removal_or_replacement_cancels_the_read_but_not_the_next_update(long serial, bool paused)
    {
        var reads = new WidgetProfileReads();
        var token = TestContext.Current.CancellationToken;
        var pending = reads.RunAsync(reads.Version, 10, async readToken =>
        {
            await Task.Delay(Timeout.Infinite, readToken);
            return 1;
        }, token);

        reads.ProfileChanged(serial, paused);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2), token));
        Assert.False(token.IsCancellationRequested);
        Assert.Equal(2, await reads.RunAsync(reads.Version, 10, _ => Task.FromResult(2), token));
    }

    [Fact]
    public async Task Stop_between_catalog_and_icon_reads_prevents_the_second_dispatch()
    {
        var reads = new WidgetProfileReads();
        var token = TestContext.Current.CancellationToken;
        var version = reads.Version;
        Assert.Equal(1, await reads.RunAsync(version, 10, _ => Task.FromResult(1), token));

        reads.ProfileChanged(10, true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reads.RunAsync<int>(version, 10,
            _ => throw new InvalidOperationException("Unexpected dispatch"), token));
    }

    [Fact]
    public async Task Discards_late_icons_even_if_the_transport_ignored_cancellation()
    {
        var reads = new WidgetProfileReads();
        var icons = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = reads.RunAsync(reads.Version, 10, _ => icons.Task, TestContext.Current.CancellationToken);

        reads.ProfileChanged(10, true);
        icons.SetResult(1);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task A_deferred_notification_does_not_cancel_a_read_for_the_resumed_profile()
    {
        var reads = new WidgetProfileReads();
        var icons = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = reads.RunAsync(reads.Version, 10, _ => icons.Task, TestContext.Current.CancellationToken);

        reads.ProfileChanged(10, false);
        icons.SetResult(1);

        Assert.Equal(1, await pending);
    }
}
