using Agnosia.Android.Commands;
using Agnosia.Models;
using Xunit;

namespace Agnosia.Unit.Android.Commands;

public sealed class WorkLaunchAcknowledgementTests
{
    [Theory]
    [InlineData("old", "target")]
    [InlineData("launch", "other")]
    [InlineData("", "target")]
    [InlineData("launch", "")]
    public void Rejects_mismatched_and_missing_identity(string launchId, string packageName)
    {
        var waiter = new WorkLaunchAcknowledgementWaiter("launch", "target");
        Assert.False(waiter.TryAccept(new(launchId, packageName, true, "attempted")));
        Assert.False(waiter.Task.IsCompleted);
    }

    [Fact]
    public async Task Callback_before_await_is_accepted_once_including_failure()
    {
        var waiter = new WorkLaunchAcknowledgementWaiter("launch", "target");
        Assert.True(waiter.TryAccept(new("launch", "target", false, "no activity")));
        Assert.False(waiter.TryAccept(new("launch", "target", true, "duplicate")));
        Assert.False((await waiter.Task).Succeeded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Definite_dispatch_refusal_returns_failure_without_waiting_for_callback(bool throws)
    {
        var waiter = new WorkLaunchAcknowledgementWaiter("launch", "target");
        var result = await waiter.DispatchAndWaitAsync(_ => throws
            ? throw new InvalidOperationException("activity unavailable")
            : Task.FromResult(OperationResult.Failure("activity unavailable")), TestContext.Current.CancellationToken);
        Assert.False(result.Succeeded);
        Assert.False(waiter.Task.IsCompleted);
    }

    [Fact]
    public async Task Replacing_a_queued_shortcut_returns_a_definite_failure_and_never_dispatches_it()
    {
        using var flow = new CancellationTokenSource();
        Action? uiAction = null;
        var started = false;
        var dispatch = new QueuedWorkLaunch(action => uiAction = action, () => started = true, flow.Token);
        var waiter = new WorkLaunchAcknowledgementWaiter("first", "target");
        var outcome = waiter.DispatchAndWaitAsync(dispatch.SendAsync, TestContext.Current.CancellationToken);
        flow.Cancel();
        Assert.False((await outcome).Succeeded);
        uiAction!();
        Assert.False(started);
        Assert.False(waiter.Task.IsCompleted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replacing_a_dispatched_shortcut_preserves_the_original_work_reply(bool success)
    {
        using var flow = new CancellationTokenSource();
        var dispatch = new QueuedWorkLaunch(action => action(), flow.Cancel, flow.Token);
        var waiter = new WorkLaunchAcknowledgementWaiter("first", "target");
        var outcome = waiter.DispatchAndWaitAsync(dispatch.SendAsync, TestContext.Current.CancellationToken);
        Assert.True(flow.IsCancellationRequested);
        Assert.False(dispatch.TryWithdraw());
        Assert.False(outcome.IsCompleted);
        Assert.False(waiter.TryAccept(new("replacement", "target", !success, "unrelated")));
        Assert.True(waiter.TryAccept(new("first", "target", success, "original")));
        var result = await outcome;
        Assert.Equal(success, result.Succeeded);
        Assert.Equal("original", result.Message);
    }

    [Fact]
    public async Task Timeout_cannot_withdraw_a_command_already_handed_to_Android()
    {
        using var timeout = new CancellationTokenSource();
        var dispatch = new QueuedWorkLaunch(action => action(), timeout.Cancel, CancellationToken.None);
        var waiter = new WorkLaunchAcknowledgementWaiter("launch", "target");
        await Assert.ThrowsAsync<WorkLaunchUnconfirmedException>(() =>
            waiter.DispatchAndWaitAsync(dispatch.SendAsync, timeout.Token));
        Assert.False(dispatch.TryWithdraw());
    }

    [Fact]
    public async Task Timeout_while_still_queued_prevents_a_late_ui_launch()
    {
        using var timeout = new CancellationTokenSource();
        Action? uiAction = null;
        var started = false;
        var dispatch = new QueuedWorkLaunch(action => uiAction = action, () => started = true, CancellationToken.None);
        var outcome = dispatch.SendAsync(timeout.Token);
        timeout.Cancel();
        try { Assert.False((await outcome).Succeeded); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        Assert.True(dispatch.TryWithdraw());
        uiAction!();
        Assert.False(started);
    }

    [Fact]
    public async Task Cancellation_after_dispatch_is_unknown_and_does_not_invent_failure_acknowledgement()
    {
        var waiter = new WorkLaunchAcknowledgementWaiter("launch", "target");
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAsync<WorkLaunchUnconfirmedException>(() => waiter.DispatchAndWaitAsync(_ =>
        {
            cancellation.Cancel();
            return Task.FromResult(OperationResult.Success("sent"));
        }, cancellation.Token));
        Assert.False(waiter.Task.IsCompleted);
    }
}
