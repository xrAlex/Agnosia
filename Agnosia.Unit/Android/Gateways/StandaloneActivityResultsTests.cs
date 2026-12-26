using Agnosia.Android.Gateways;
using Xunit;

namespace Agnosia.Unit.Android.Gateways;

public sealed class StandaloneActivityResultsTests
{
    [Fact]
    public async Task Late_consent_cannot_approve_a_replacement_launch()
    {
        using var old = new CancellationTokenSource();
        var firstCode = 0;
        var oldRequests = new StandaloneActivityResults<bool>();
        var first = oldRequests.StartAsync(run => run(), code => firstCode = code,
            Timeout.InfiniteTimeSpan, old.Token);
        old.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        var currentCode = 0;
        var requests = new StandaloneActivityResults<bool>();
        var current = requests.StartAsync(run => run(), code => currentCode = code,
            Timeout.InfiniteTimeSpan, TestContext.Current.CancellationToken);
        Assert.NotEqual(firstCode, currentCode);
        requests.Complete(firstCode, true);
        Assert.False(current.IsCompleted);
        requests.Complete(currentCode, false);
        Assert.False(await current);
    }

    [Fact]
    public async Task Cancellation_before_ui_dispatch_prevents_a_stale_dialog()
    {
        using var source = new CancellationTokenSource();
        Action? posted = null;
        var started = false;
        var result = new StandaloneActivityResults<bool>().StartAsync(
            run => posted = run, _ => started = true, Timeout.InfiniteTimeSpan, source.Token);
        source.Cancel();
        posted!();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result);
        Assert.False(started);
    }

    [Fact]
    public async Task Timed_out_command_cannot_start_on_a_late_dispatch()
    {
        var requests = new StandaloneActivityResults<bool>();
        Action? posted = null;
        var started = false;
        await Assert.ThrowsAsync<TimeoutException>(() => requests.StartAsync(
            run => posted = run, _ => started = true, TimeSpan.Zero, TestContext.Current.CancellationToken));
        posted!();
        Assert.False(started);
    }

    [Fact]
    public async Task Activity_results_match_their_own_requests_in_reverse_order()
    {
        var requests = new StandaloneActivityResults<string>();
        var codes = new List<int>();
        var token = TestContext.Current.CancellationToken;
        var first = requests.StartAsync(run => run(), codes.Add, Timeout.InfiniteTimeSpan, token);
        var second = requests.StartAsync(run => run(), codes.Add, Timeout.InfiniteTimeSpan, token);
        requests.Complete(codes[1], "second");
        requests.Complete(codes[0], "first");
        Assert.Equal("second", await second);
        Assert.Equal("first", await first);
    }
}
