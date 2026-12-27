using Agnosia.Android.Vpn;
using Xunit;

namespace Agnosia.Unit.Android.Vpn;

public sealed class VpnRestoreOwnershipStateTests
{
    private static readonly VpnRestoreOwner OwnerA = new("launch-a", "com.example.a");
    private static readonly VpnRestoreOwner OwnerB = new("launch-b", "com.example.b");

    [Fact]
    public void First_takeover_needs_a_retry_before_dispatch_and_until_commit()
    {
        var pending = VpnRestoreOwnershipState.Empty.Begin(OwnerA);
        var takeover = pending.RequireRestore();
        var dispatched = takeover with { PendingLaunchDispatched = true };
        var committed = dispatched.Commit(OwnerA);

        Assert.Null(pending.GetRetryOwner());
        Assert.Null((pending with { PendingLaunchDispatched = true }).GetRetryOwner());
        Assert.Equal(OwnerA, takeover.GetRetryOwner());
        Assert.Equal(OwnerA, dispatched.GetRetryOwner());
        Assert.Null(committed.GetRetryOwner());
        Assert.Equal(OwnerA, committed.MarkRestoreReady(OwnerA.PackageName, OwnerA.LaunchId).GetRetryOwner());
    }

    [Fact]
    public void Inherited_launch_only_needs_its_own_retry_after_dispatch()
    {
        var active = VpnRestoreOwnershipState.Empty.Begin(OwnerA).RequireRestore().Commit(OwnerA);
        var pending = active.Begin(OwnerB);
        var dispatched = pending with { PendingLaunchDispatched = true };

        Assert.Null(pending.GetRetryOwner());
        Assert.Equal(OwnerB, dispatched.GetRetryOwner());
        Assert.Null(dispatched.Abort(OwnerB).GetRetryOwner());
        Assert.Null(VpnRestoreOwnershipState.Legacy.Begin(OwnerB).GetRetryOwner());
    }

    [Fact]
    public void Commit_second_owner_replaces_first_without_clearing_restore_obligation()
    {
        var state = VpnRestoreOwnershipState.Empty
            .Begin(OwnerA)
            .RequireRestore()
            .Commit(OwnerA)
            .Begin(OwnerB)
            .Commit(OwnerB);

        Assert.True(state.RestoreRequired);
        Assert.Equal(OwnerB, state.ActiveOwner);
        Assert.Null(state.PendingOwner);
    }

    [Fact]
    public void Abort_second_owner_preserves_first_owner()
    {
        var owned = VpnRestoreOwnershipState.Empty
            .Begin(OwnerA)
            .RequireRestore()
            .Commit(OwnerA);

        var aborted = owned.Begin(OwnerB).Abort(OwnerB);

        Assert.True(aborted.RestoreRequired);
        Assert.Equal(OwnerA, aborted.ActiveOwner);
        Assert.Null(aborted.PendingOwner);
    }

    [Fact]
    public void Callback_matches_launch_identity_not_only_package()
    {
        var oldOwner = new VpnRestoreOwner("launch-old", "com.example.same");
        var currentOwner = new VpnRestoreOwner("launch-new", "com.example.same");
        var current = VpnRestoreOwnershipState.Empty
            .Begin(currentOwner)
            .RequireRestore()
            .Commit(currentOwner);

        Assert.False(current.MatchesCallback(oldOwner.PackageName, oldOwner.LaunchId));
        Assert.True(current.MatchesCallback(currentOwner.PackageName, currentOwner.LaunchId));
    }

    [Fact]
    public void Confirmed_callback_marks_only_the_matching_owner_ready_for_restore()
    {
        var current = VpnRestoreOwnershipState.Empty
            .Begin(OwnerA)
            .RequireRestore()
            .Commit(OwnerA);

        var ignored = current.MarkRestoreReady(OwnerB.PackageName, OwnerB.LaunchId);
        var ready = current.MarkRestoreReady(OwnerA.PackageName, OwnerA.LaunchId);

        Assert.Equal(current, ignored);
        Assert.True(ready.RestoreReady);
        Assert.Equal(OwnerA, ready.ActiveOwner);
    }

    [Fact]
    public void Begin_rejects_a_second_simultaneous_pending_owner()
    {
        var state = VpnRestoreOwnershipState.Empty.Begin(OwnerA);

        Assert.Throws<InvalidOperationException>(() => state.Begin(OwnerB));
    }

    [Fact]
    public void ClearAfterRestore_removes_the_entire_obligation()
    {
        var owned = VpnRestoreOwnershipState.Empty
            .Begin(OwnerA)
            .RequireRestore()
            .Commit(OwnerA);

        var cleared = owned.ClearAfterRestore();

        Assert.Equal(VpnRestoreOwnershipState.Empty, cleared);
    }

    [Fact]
    public void Legacy_callback_matches_only_legacy_ownership()
    {
        Assert.True(VpnRestoreOwnershipState.Legacy.MatchesCallback("com.example.legacy", null));

        var current = VpnRestoreOwnershipState.Empty
            .Begin(OwnerA)
            .RequireRestore()
            .Commit(OwnerA);
        Assert.False(current.MatchesCallback(OwnerA.PackageName, null));
    }

    [Theory]
    [InlineData("", "com.example.app")]
    [InlineData("launch-id", "")]
    [InlineData(" ", "com.example.app")]
    [InlineData("launch-id", " ")]
    public void Owner_rejects_blank_identity(string launchId, string packageName)
    {
        Assert.Throws<ArgumentException>(() => new VpnRestoreOwner(launchId, packageName));
    }
}
