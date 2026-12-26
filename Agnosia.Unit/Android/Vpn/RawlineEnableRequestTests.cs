using Agnosia.Android.Vpn;
using Agnosia.Models;
using Xunit;

namespace Agnosia.Unit.Android.Vpn;

public sealed class RawlineEnableRequestTests
{
    [Fact]
    public void Retry_after_rollback_or_process_restart_must_not_prompt_again_for_the_same_launch()
    {
        var owner = new VpnRestoreOwner("first", "test.package");
        var pending = VpnRestoreOwnershipState.Empty.Begin(owner).RequireRestore();
        string? remembered = null;
        var attempts = 0;
        OperationResult Request(VpnRestoreOwnershipState state) =>
            RawlineEnableRequest.SendOnce(state, remembered,
                () => { attempts++; return OperationResult.Success("dispatched"); }, id => remembered = id);

        Assert.True(Request(pending).Succeeded);
        var ready = pending.Commit(owner).MarkRestoreReady(owner.PackageName, owner.LaunchId);
        Assert.True(VpnRestoreOwnershipCodec.TryDeserialize(VpnRestoreOwnershipCodec.Serialize(ready), out var restored));
        var retry = Request(restored);
        Assert.False(retry.Succeeded);
        Assert.Contains("вручную", retry.Message);
        Assert.Equal(1, attempts);

        var next = new VpnRestoreOwner("second", owner.PackageName);
        Assert.True(Request(ready.ClearAfterRestore().Begin(next).RequireRestore().Commit(next)).Succeeded);
        Assert.Equal(2, attempts);
        Assert.Equal(next.LaunchId, remembered);
    }

    [Fact]
    public void Dispatch_requires_a_durable_reservation_and_an_unknown_outcome_keeps_it()
    {
        var owner = new VpnRestoreOwner("current", "test.package");
        var state = VpnRestoreOwnershipState.Empty.Begin(owner).RequireRestore();
        var calls = 0;
        string? remembered = null;
        OperationResult Send()
        {
            calls++;
            Assert.Equal(owner.LaunchId, remembered);
            throw new InvalidOperationException("unknown dispatch outcome");
        }

        Assert.Throws<IOException>(() => RawlineEnableRequest.SendOnce(state, null, Send,
            _ => throw new IOException("storage failed")));
        Assert.Equal(0, calls);
        Assert.Throws<InvalidOperationException>(() => RawlineEnableRequest.SendOnce(state, null, Send,
            id => remembered = id));
        Assert.False(RawlineEnableRequest.SendOnce(state, remembered, Send, id => remembered = id).Succeeded);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Failed_dispatch_can_be_retried_and_no_command_is_issued_without_an_owner()
    {
        string? remembered = null;
        var attempts = 0;
        OperationResult Send() => ++attempts == 1 ? OperationResult.Failure("missing") : OperationResult.Success("sent");
        OperationResult Request(VpnRestoreOwnershipState state) =>
            RawlineEnableRequest.SendOnce(state, remembered, Send, id => remembered = id);

        Assert.False(Request(VpnRestoreOwnershipState.Empty).Succeeded);
        Assert.Equal(0, attempts);
        Assert.False(Request(VpnRestoreOwnershipState.Legacy).Succeeded);
        Assert.Null(remembered);
        Assert.True(Request(VpnRestoreOwnershipState.Legacy).Succeeded);
        Assert.False(Request(VpnRestoreOwnershipState.Legacy).Succeeded);
        Assert.Equal(2, attempts);
    }
}
