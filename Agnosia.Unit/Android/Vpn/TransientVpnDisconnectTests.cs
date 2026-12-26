using Agnosia.Android.Vpn;
using Agnosia.Models;
using Xunit;

namespace Agnosia.Unit.Android.Vpn;

public sealed class TransientVpnDisconnectTests
{
    [Fact]
    public async Task Cancellation_before_dispatch_does_not_start_the_service()
    {
        var disconnect = new TransientVpnDisconnect(TimeSpan.Zero);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            disconnect.RunAsync(_ => throw new InvalidOperationException(), cancellation.Token));
    }

    [Fact]
    public async Task Cancellation_after_dispatch_waits_for_close_before_rollback()
    {
        var disconnect = new TransientVpnDisconnect(TimeSpan.FromSeconds(15));
        using var cancellation = new CancellationTokenSource();
        string? id = null;
        var restores = 0;
        var launch = WorkLaunchVpnTransaction.ExecuteAsync(
            _ => Task.FromResult(OperationResult.Success("ready")),
            async token => WorkLaunchVpnTakeoverResult.Acquired(await disconnect.RunAsync(
                value => { id = value; return true; }, token)),
            _ => throw new InvalidOperationException("Canceled launch must not be forwarded"),
            () => { restores++; return Task.FromResult(OperationResult.Success("restored")); },
            () => true, cancellation.Token);

        cancellation.Cancel();
        Assert.False(launch.IsCompleted);
        Assert.Equal(0, restores);
        var request = Assert.IsType<TransientVpnDisconnect.Request>(disconnect.TryClaim(id));
        Assert.Null(disconnect.TryClaim(id));
        request.Complete(OperationResult.Success("closed"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => launch);
        Assert.Equal(1, restores);
    }

    [Fact]
    public async Task Canceling_one_waiter_does_not_cancel_the_shared_operation()
    {
        var disconnect = new TransientVpnDisconnect(TimeSpan.FromSeconds(15));
        using var cancellation = new CancellationTokenSource();
        string? id = null;
        var first = disconnect.RunAsync(value => { id = value; return true; }, cancellation.Token);
        var request = Assert.IsType<TransientVpnDisconnect.Request>(disconnect.TryClaim(id));
        cancellation.Cancel();
        var other = disconnect.RunAsync(_ => throw new InvalidOperationException(), CancellationToken.None);

        Assert.False(first.IsCompleted);
        Assert.False(other.IsCompleted);
        request.Complete(OperationResult.Success("closed"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.True((await other).Succeeded);
    }

    [Fact]
    public async Task Expired_or_rejected_service_start_cannot_claim_a_later_request()
    {
        var disconnect = new TransientVpnDisconnect(TimeSpan.Zero);
        string? expired = null;
        var missing = await disconnect.RunAsync(id => { expired = id; return true; }, CancellationToken.None);
        Assert.False(missing.Succeeded);
        Assert.False((await disconnect.RunAsync(_ => false, CancellationToken.None)).Succeeded);

        TransientVpnDisconnect.Request? active = null;
        var next = disconnect.RunAsync(id =>
        {
            Assert.NotEqual(expired, id);
            Assert.Null(disconnect.TryClaim(expired));
            active = disconnect.TryClaim(id);
            return true;
        }, CancellationToken.None);

        Assert.NotNull(active);
        Assert.False(next.IsCompleted);
        active.Complete(OperationResult.Success("new request"));
        Assert.True((await next).Succeeded);
    }

    [Fact]
    public async Task Revoke_waits_for_worker_cleanup_and_late_completion_cannot_finish_the_next_attempt()
    {
        var disconnect = new TransientVpnDisconnect(TimeSpan.FromSeconds(15));
        string? id = null;
        var first = disconnect.RunAsync(value => { id = value; return true; }, CancellationToken.None);
        var old = Assert.IsType<TransientVpnDisconnect.Request>(disconnect.TryClaim(id));
        old.Revoke();
        Assert.False(first.IsCompleted);
        old.Complete(OperationResult.Success("closed"));
        Assert.False((await first).Succeeded);

        var second = disconnect.RunAsync(value => { id = value; return true; }, CancellationToken.None);
        var current = Assert.IsType<TransientVpnDisconnect.Request>(disconnect.TryClaim(id));
        old.Complete(OperationResult.Failure("late rejection"));
        Assert.False(second.IsCompleted);
        current.Complete(OperationResult.Success("closed"));
        Assert.True((await second).Succeeded);
    }
}
