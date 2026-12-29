using Agnosia.Android.Api.Commands;
using Agnosia.Android.Services;
using Xunit;

namespace Agnosia.Unit.Android.Services;

public sealed class HiddenAppSessionStoreStateTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    [Fact]
    public void Widget_freeze_completes_active_and_replaced_sessions_without_changing_other_retries()
    {
        var previous = CreateSession("previous", "com.example.previous") with { ParentCallbackLaunchId = "old" };
        var active = CreateSession("active", "com.example.active") with { PreviousSession = previous };
        var temporary = CreateSession("temporary", "com.example.temporary");
        var state = HiddenAppSessionStoreState.Empty.StartOrReplace(previous, Now).StartOrReplace(active, Now)
            .RecordHideFailure(previous.SessionId, Now)
            .ReservePendingHide(temporary, HiddenAppSessionStoreState.TemporaryPolicyVisibilityReason, Now);

        var prepared = state.PrepareForWidgetFreeze(Now);

        Assert.Null(prepared.ActiveSession);
        Assert.Equal(3, prepared.PendingHides.Length);
        var oldHide = Assert.Single(prepared.PendingHides, item => item.Session.SessionId == previous.SessionId);
        Assert.Equal(HiddenAppSessionStoreState.WidgetFreezeReason, oldHide.Reason);
        Assert.Equal(1, oldHide.FailedAttempts);
        Assert.Equal(HiddenAppSessionStoreState.TemporaryPolicyVisibilityReason,
            Assert.Single(prepared.PendingHides, item => item.Session.SessionId == temporary.SessionId).Reason);
        var completed = prepared.ConfirmHidden(previous.SessionId, Now);
        Assert.True(completed.HasCompletedLaunch(previous.PackageName, "old"));
    }

    [Fact]
    public void Widget_freeze_recovers_a_previous_session_after_interrupted_reservation()
    {
        var previous = CreateSession("previous", "com.example.previous");
        var active = CreateSession("active", "com.example.active") with { PreviousSession = previous };
        var state = HiddenAppSessionStoreState.Empty.StartOrReplace(active, Now);

        var prepared = state.PrepareForWidgetFreeze(Now);

        Assert.Null(prepared.ActiveSession);
        Assert.Equal(2, prepared.PendingHides.Length);
        Assert.Same(prepared, prepared.PrepareForWidgetFreeze(Now));
    }

    [Fact]
    public void Widget_freeze_does_not_restore_a_manually_visible_package()
    {
        var session = CreateSession("active", "com.example.visible");
        var visible = HiddenAppSessionStoreState.Empty.StartOrReplace(session, Now)
            .CompletePackage(session.PackageName, "isolation_disabled", Now);

        Assert.Empty(visible.PrepareForWidgetFreeze(Now).GetPackagesAwaitingHide());
    }

    [Fact]
    public void Manual_freeze_completes_active_session_and_preserves_parent_notification()
    {
        var active = CreateSession("active", "com.example.active") with { ParentCallbackLaunchId = "launch" };
        var state = HiddenAppSessionStoreState.Empty.StartOrReplace(active, Now);

        var completed = state.CompletePackage(active.PackageName, "manual_freeze", Now);

        Assert.Null(completed.ActiveSession);
        Assert.Empty(completed.PendingHides);
        Assert.Empty(completed.GetPackagesAwaitingHide());
        Assert.True(completed.HasCompletedLaunch(active.PackageName, "launch"));
        Assert.False(completed.HasCompletedLaunch(active.PackageName, "other-launch"));
        Assert.Equal("launch", Assert.Single(completed.PendingParentNotifications).Session.ParentCallbackLaunchId);
    }

    [Fact]
    public void Disabling_isolation_cancels_automatic_hide_and_preserves_the_launch_callback()
    {
        var session = CreateSession("running", "com.example.chat") with { ParentCallbackLaunchId = "launch" };
        var state = HiddenAppSessionStoreState.Empty.StartOrReplace(session, Now);

        var visible = state.CompletePackage(session.PackageName, "isolation_disabled", Now);

        Assert.False(visible.RequiresPackageMonitoring);
        Assert.Empty(visible.PrepareForCleanup(Now).GetPackagesAwaitingHide());
        var notification = Assert.Single(visible.PendingParentNotifications);
        Assert.Equal("isolation_disabled", notification.Reason);
        Assert.Equal("launch", notification.Session.ParentCallbackLaunchId);
        Assert.Same(visible, visible.CompletePackage(session.PackageName, "isolation_disabled", Now));
    }

    [Fact]
    public void Disabling_isolation_cancels_a_pending_retry_without_affecting_another_app()
    {
        var session = CreateSession("retry", "com.example.chat") with { ParentCallbackLaunchId = "launch" };
        var other = CreateSession("other", "com.example.other");
        var state = HiddenAppSessionStoreState.Empty
            .StartOrReplace(session, Now)
            .BeginCompletion(session.SessionId, "background", Now)
            .RecordHideFailure(session.SessionId, Now)
            .StartOrReplace(other, Now);

        var visible = state.CompletePackage(session.PackageName, "isolation_disabled", Now);

        Assert.Same(other, visible.ActiveSession);
        Assert.Empty(visible.GetDuePendingHides(Now.AddMinutes(1)));
        Assert.Equal("isolation_disabled", Assert.Single(visible.PendingParentNotifications).Reason);
        Assert.True(visible.HasCompletedLaunch(session.PackageName, "launch"));
    }

    [Fact]
    public void Canceled_reservation_does_not_restore_explicitly_unfrozen_previous_package()
    {
        var previous = CreateSession("previous", "com.example.chat") with { ParentCallbackLaunchId = "old" };
        var reserved = CreateSession("reserved", "com.example.other") with { PreviousSession = previous };
        var state = HiddenAppSessionStoreState.Empty.StartOrReplace(previous, Now).StartOrReplace(reserved, Now);

        var visible = state.CompletePackage(previous.PackageName, "isolation_disabled", Now);

        Assert.Equal(reserved.PackageName, Assert.Single(visible.GetPackagesAwaitingHide()));
        Assert.Empty(visible.PendingParentNotifications);
        Assert.True(visible.CancelActive(reserved.SessionId).IsEmpty);
    }

    [Fact]
    public void New_launch_replaces_completed_notification_for_same_package()
    {
        var active = CreateSession("active", "com.example.active") with { ParentCallbackLaunchId = "old-launch" };
        var state = HiddenAppSessionStoreState.Empty.StartOrReplace(active, Now)
            .CompletePackage(active.PackageName, "manual_freeze", Now);

        var resumed = state.StartOrReplace(active with { SessionId = "new", ParentCallbackLaunchId = "new-launch" }, Now);

        Assert.False(resumed.HasCompletedLaunch(active.PackageName, "old-launch"));
        Assert.False(resumed.HasCompletedLaunch(active.PackageName, "new-launch"));
        Assert.Empty(resumed.PendingParentNotifications);
    }

    [Fact]
    public void Isolation_tracks_active_and_pending_packages_but_not_completed_notifications()
    {
        var first = CreateSession("first", "com.example.first");
        var second = CreateSession("second", "com.example.second") with { ParentCallbackLaunchId = "launch" };
        var state = HiddenAppSessionStoreState.Empty.StartOrReplace(first, Now).StartOrReplace(second, Now);

        Assert.True(state.GetPackagesAwaitingHide().SetEquals(["com.example.first", "com.example.second"]));

        var completed = state.CompletePackage(second.PackageName, "manual_freeze", Now);

        Assert.Equal("com.example.first", Assert.Single(completed.GetPackagesAwaitingHide()));
        Assert.Single(completed.PendingParentNotifications);
    }

    [Fact]
    public void BeginCompletion_moves_active_session_to_pending()
    {
        var active = CreateSession("session-a", "com.example.a");
        var state = HiddenAppSessionStoreState.Empty.StartOrReplace(active, Now);

        var completed = state.BeginCompletion(active.SessionId, "task_removed", Now);

        Assert.Null(completed.ActiveSession);
        var pending = Assert.Single(completed.PendingHides);
        Assert.Equal(active.SessionId, pending.Session.SessionId);
        Assert.Equal("task_removed", pending.Reason);
        Assert.Equal(0, pending.FailedAttempts);
        Assert.Equal(Now.ToUnixTimeMilliseconds(), pending.NextAttemptAtUnixTimeMilliseconds);
    }

    [Fact]
    public void StartOrReplace_moves_different_package_to_pending_and_keeps_new_active()
    {
        var first = CreateSession("session-a", "com.example.a");
        var second = CreateSession("session-b", "com.example.b");

        var state = HiddenAppSessionStoreState.Empty
            .StartOrReplace(first, Now)
            .StartOrReplace(second, Now);

        Assert.Equal(second.SessionId, state.ActiveSession?.SessionId);
        var pending = Assert.Single(state.PendingHides);
        Assert.Equal(first.SessionId, pending.Session.SessionId);
        Assert.Equal(HiddenAppSessionStoreState.SessionReplacedReason, pending.Reason);
    }

    [Fact]
    public void StartOrReplace_same_package_does_not_schedule_rehide()
    {
        var first = CreateSession("session-a", "com.example.same");
        var second = CreateSession("session-b", "com.example.same");

        var state = HiddenAppSessionStoreState.Empty
            .StartOrReplace(first, Now)
            .StartOrReplace(second, Now);

        Assert.Equal(second.SessionId, state.ActiveSession?.SessionId);
        Assert.Empty(state.PendingHides);
        Assert.Same(state, state.BeginCompletion(first.SessionId, "stale", Now));
    }

    [Fact]
    public void StartOrReplace_same_package_cancels_older_pending_rehide()
    {
        var previous = CreateSession("session-old", "com.example.same");
        var next = CreateSession("session-new", "com.example.same");
        var state = HiddenAppSessionStoreState.Empty
            .StartOrReplace(previous, Now)
            .BeginCompletion(previous.SessionId, "task_removed", Now);

        var restarted = state.StartOrReplace(next, Now);

        Assert.Equal(next.SessionId, restarted.ActiveSession?.SessionId);
        Assert.Empty(restarted.PendingHides);
    }

    // Catches a failed launch clearing a newer reservation that arrived meanwhile.
    [Fact]
    public void CancelActive_removes_only_the_matching_launch_reservation()
    {
        var current = CreateSession("session-current", "com.example.current");
        var state = HiddenAppSessionStoreState.Empty.StartOrReplace(current, Now);

        var staleCancellation = state.CancelActive("session-stale");
        var matchingCancellation = state.CancelActive(current.SessionId);

        Assert.Same(state, staleCancellation);
        Assert.Null(matchingCancellation.ActiveSession);
    }

    // Catches losing the durable rollback obligation before a policy operation unhides a package.
    [Theory]
    [InlineData("com.example.same")]
    [InlineData("com.example.other")]
    public void Failed_launch_restores_previous_monitor_and_cancels_its_staged_hide(string nextPackage)
    {
        var previous = CreateSession("previous", "com.example.same");
        var reserved = CreateSession("reserved", nextPackage) with { PreviousSession = previous };
        var state = HiddenAppSessionStoreState.Empty.StartOrReplace(previous, Now).StartOrReplace(reserved, Now);
        Assert.True(HiddenAppSessionStoreCodec.TryDeserialize(HiddenAppSessionStoreCodec.Serialize(state), out var restored));
        var aborted = restored.CancelActive(reserved.SessionId);
        Assert.Equal(previous.SessionId, aborted.ActiveSession?.SessionId);
        Assert.Empty(aborted.PendingHides);
    }

    // Catches losing the durable rollback obligation before a policy operation unhides a package.
    [Fact]
    public void ReservePendingHide_preserves_active_session_and_records_cleanup_before_unhide()
    {
        var active = CreateSession("session-active", "com.example.active");
        var cleanup = CreateSession("cleanup-a", "com.example.policy");
        var state = HiddenAppSessionStoreState.Empty.StartOrReplace(active, Now);

        var reserved = state.ReservePendingHide(
            cleanup,
            HiddenAppSessionStoreState.TemporaryPolicyVisibilityReason,
            Now);

        Assert.Equal(active.SessionId, reserved.ActiveSession?.SessionId);
        var pending = Assert.Single(reserved.PendingHides);
        Assert.Equal(cleanup.SessionId, pending.Session.SessionId);
        Assert.Equal(HiddenAppSessionStoreState.TemporaryPolicyVisibilityReason, pending.Reason);
    }

    // Catches a stale callback obligation winning over a newer launch of the same package.
    [Fact]
    public void StartOrReplace_same_package_supersedes_older_parent_notification()
    {
        var previous = CreateSession("session-old", "com.example.same") with
        {
            ParentCallbackLaunchId = "launch-old"
        };
        var next = CreateSession("session-new", "com.example.same") with
        {
            ParentCallbackLaunchId = "launch-new"
        };
        var state = HiddenAppSessionStoreState.Empty
            .StartOrReplace(previous, Now)
            .BeginCompletion(previous.SessionId, "target_inactive", Now)
            .ConfirmHidden(previous.SessionId, Now);

        var restarted = state.StartOrReplace(next, Now.AddSeconds(1));

        Assert.Equal("launch-new", restarted.GetPersistedLaunchId("com.example.same"));
        Assert.Empty(restarted.PendingParentNotifications);
    }

    [Fact]
    public void RecordHideFailure_keeps_pending_session_and_schedules_next_attempt()
    {
        var session = CreateSession("session-a", "com.example.a");
        var state = HiddenAppSessionStoreState.Empty
            .StartOrReplace(session, Now)
            .BeginCompletion(session.SessionId, "task_removed", Now);

        var failed = state.RecordHideFailure(session.SessionId, Now);

        var pending = Assert.Single(failed.PendingHides);
        Assert.Equal(1, pending.FailedAttempts);
        Assert.Equal(Now.AddSeconds(1).ToUnixTimeMilliseconds(), pending.NextAttemptAtUnixTimeMilliseconds);
        Assert.Empty(failed.GetDuePendingHides(Now));
        Assert.Equal(session.SessionId, Assert.Single(failed.GetDuePendingHides(Now.AddSeconds(1))).Session.SessionId);
    }

    [Fact]
    public void ConfirmHidden_removes_only_matching_pending_identity()
    {
        var first = CreatePending("session-a", "com.example.a");
        var second = CreatePending("session-b", "com.example.b");
        var state = new HiddenAppSessionStoreState(null, [first, second], []);

        var confirmed = state.ConfirmHidden(first.Session.SessionId, Now);

        Assert.Equal(second.Session.SessionId, Assert.Single(confirmed.PendingHides).Session.SessionId);
    }

    [Fact]
    public void Confirming_old_identity_does_not_remove_new_same_package_session()
    {
        var active = CreateSession("session-new", "com.example.same");
        var stalePending = CreatePending("session-old", "com.example.same");
        var state = new HiddenAppSessionStoreState(active, [stalePending], []);

        var confirmed = state.ConfirmHidden(stalePending.Session.SessionId, Now);

        Assert.Equal(active.SessionId, confirmed.ActiveSession?.SessionId);
        Assert.Empty(confirmed.PendingHides);
    }

    // Catches dropping the cross-profile recovery identity before the parent accepted notification.
    [Fact]
    public void ConfirmHidden_creates_durable_parent_notification()
    {
        var session = CreateSession("session-a", "com.example.a") with
        {
            ParentCallbackLaunchId = "launch-a"
        };
        var state = HiddenAppSessionStoreState.Empty
            .StartOrReplace(session, Now)
            .BeginCompletion(session.SessionId, "target_inactive", Now);

        var confirmed = state.ConfirmHidden(session.SessionId, Now);

        Assert.Empty(confirmed.PendingHides);
        var notification = Assert.Single(confirmed.PendingParentNotifications);
        Assert.Equal("launch-a", notification.Session.ParentCallbackLaunchId);
        Assert.False(confirmed.IsEmpty);
    }

    // Ловит преждевременное восстановление VPN предыдущей сессии после передачи ownership новой.
    [Fact]
    public void ConfirmHidden_for_replaced_session_does_not_notify_parent()
    {
        var session = CreateSession("session-a", "com.example.a") with
        {
            ParentCallbackLaunchId = "launch-a"
        };
        var state = HiddenAppSessionStoreState.Empty
            .StartOrReplace(session, Now)
            .BeginCompletion(session.SessionId, HiddenAppSessionStoreState.SessionReplacedReason, Now);

        var confirmed = state.ConfirmHidden(session.SessionId, Now);

        Assert.True(confirmed.IsEmpty);
        Assert.Empty(confirmed.PendingHides);
        Assert.Empty(confirmed.PendingParentNotifications);
    }

    [Fact]
    public void GetPersistedLaunchId_prefers_active_over_older_pending_work()
    {
        var pending = CreateSession("session-pending", "com.example.same") with
        {
            ParentCallbackLaunchId = "launch-old"
        };
        var active = CreateSession("session-active", "com.example.same") with
        {
            ParentCallbackLaunchId = "launch-current"
        };
        var state = new HiddenAppSessionStoreState(
            active,
            [new HiddenAppPendingHideState(pending, "target_inactive", 0, Now.ToUnixTimeMilliseconds())],
            []);

        Assert.Equal("launch-current", state.GetPersistedLaunchId("com.example.same"));
    }

    [Fact]
    public void RecordParentNotificationFailure_keeps_identity_for_reconciliation()
    {
        var session = CreateSession("session-a", "com.example.a") with
        {
            ParentCallbackLaunchId = "launch-a"
        };
        var state = HiddenAppSessionStoreState.Empty
            .StartOrReplace(session, Now)
            .BeginCompletion(session.SessionId, "target_inactive", Now)
            .ConfirmHidden(session.SessionId, Now);

        var failed = state.RecordParentNotificationFailure(session.SessionId, Now);

        var pending = Assert.Single(failed.PendingParentNotifications);
        Assert.Equal(1, pending.FailedAttempts);
        Assert.Equal("launch-a", failed.GetPersistedLaunchId("com.example.a"));
    }

    // Catches an acknowledgement for one launch deleting another launch's durable recovery record.
    [Fact]
    public void ConfirmParentNotification_requires_matching_package_and_launch_identity()
    {
        var session = CreateSession("session-a", "com.example.a") with
        {
            ParentCallbackLaunchId = "launch-a"
        };
        var state = HiddenAppSessionStoreState.Empty
            .StartOrReplace(session, Now)
            .BeginCompletion(session.SessionId, "target_inactive", Now)
            .ConfirmHidden(session.SessionId, Now);

        var wrongPackage = state.ConfirmParentNotification("com.example.other", "launch-a");
        var wrongLaunch = state.ConfirmParentNotification("com.example.a", "launch-other");
        var confirmed = state.ConfirmParentNotification("com.example.a", "launch-a");

        Assert.Same(state, wrongPackage);
        Assert.Same(state, wrongLaunch);
        Assert.Equal("launch-a", state.GetPersistedLaunchId(session.PackageName));
        Assert.Empty(confirmed.PendingParentNotifications);
        Assert.Null(confirmed.GetPersistedLaunchId(session.PackageName));
        Assert.Same(confirmed, confirmed.ConfirmParentNotification(session.PackageName, "launch-a"));
    }

    [Fact]
    public void Startup_restores_current_and_legacy_monitoring_but_not_an_earlier_boot()
    {
        var session = CreateSession("session", "com.example.active") with { BootCount = 3 };
        var state = HiddenAppSessionStoreState.Empty.StartOrReplace(session, Now);

        Assert.True(state.ShouldResumeMonitoringOnStartup(3));
        Assert.True(state.StartOrReplace(session with { BootCount = null }, Now).ShouldResumeMonitoringOnStartup(3));
        Assert.False(state.ShouldResumeMonitoringOnStartup(4));
        Assert.True(state.BeginCompletion(session.SessionId, "inactive", Now).ShouldResumeMonitoringOnStartup(3));
    }

    [Fact]
    public void Startup_does_not_resume_monitoring_manually_exposed_apps_or_parent_callbacks()
    {
        var session = CreateSession("session", "com.example.active") with { BootCount = 3, ParentCallbackLaunchId = "id" };
        var released = HiddenAppSessionStoreState.Empty.StartOrReplace(session, Now)
            .CompletePackage(session.PackageName, "isolation_disabled", Now);

        Assert.True(released.HasCompletedLaunch(session.PackageName, "id"));
        Assert.False(released.ShouldResumeMonitoringOnStartup(3));
        Assert.False(HiddenAppSessionStoreState.Empty.ShouldResumeMonitoringOnStartup(3));
    }

    [Fact]
    public void Resuming_a_paused_profile_restores_observation_without_immediately_freezing_the_current_launch()
    {
        var session = CreateSession("active", "com.example.active") with { BootCount = 3 };
        var state = HiddenAppSessionStoreState.Empty.StartOrReplace(session, Now);

        var resumed = state.PrepareForCleanup(Now.AddMinutes(1), beforeBoot: 3);

        Assert.True(resumed.ShouldResumeMonitoringOnStartup(3));
        Assert.Same(session, resumed.ActiveSession);
        Assert.Empty(resumed.PendingHides);
        Assert.False(resumed.CompletePackage(session.PackageName, "isolation_disabled", Now.AddMinutes(1))
            .ShouldResumeMonitoringOnStartup(3));
    }

    [Fact]
    public void Boot_cleanup_hides_an_earlier_session_and_preserves_the_parent_callback()
    {
        var old = CreateSession("old", "com.example.active") with { BootCount = 3, ParentCallbackLaunchId = "launch" };
        var state = HiddenAppSessionStoreState.Empty.StartOrReplace(old, Now);

        Assert.True(state.HasSessionsFromEarlierBoot(4));
        var prepared = state.PrepareForCleanup(Now, beforeBoot: 4);
        Assert.Null(prepared.ActiveSession);
        var pending = Assert.Single(prepared.PendingHides);
        Assert.Equal(HiddenAppSessionStoreState.RebootReason, pending.Reason);
        Assert.True(prepared.HasSessionsFromEarlierBoot(4));

        var completed = prepared.ConfirmHidden(old.SessionId, Now);
        Assert.False(completed.HasSessionsFromEarlierBoot(4));
        Assert.True(completed.HasCompletedLaunch(old.PackageName, "launch"));
    }

    [Theory]
    [InlineData(4, 4)]
    [InlineData(5, 4)]
    [InlineData(-1, 4)]
    [InlineData(4, -1)]
    public void Interactive_startup_skips_current_or_unknown_boot_sessions(int sessionBoot, int currentBoot)
    {
        var session = CreateSession("session", "com.example.active") with { BootCount = sessionBoot };
        var state = HiddenAppSessionStoreState.Empty.StartOrReplace(session, Now);

        Assert.False(state.HasSessionsFromEarlierBoot(currentBoot));
        Assert.Same(state, state.PrepareForCleanup(Now, currentBoot));
        Assert.Null(state.PrepareForCleanup(Now).ActiveSession);
    }

    [Fact]
    public void Delayed_boot_cleanup_does_not_hide_a_relaunched_or_manually_released_app()
    {
        var old = CreateSession("old", "com.example.active") with { BootCount = 3 };
        var current = CreateSession("new", old.PackageName) with { BootCount = 4 };
        var pending = HiddenAppSessionStoreState.Empty.StartOrReplace(old, Now).PrepareForCleanup(Now, 4);

        var relaunched = pending.StartOrReplace(current, Now).PrepareForCleanup(Now, 4);
        Assert.Same(current, relaunched.ActiveSession);
        Assert.Empty(relaunched.PendingHides);
        var released = pending.CompletePackage(old.PackageName, "isolation_disabled", Now);
        Assert.True(released.PrepareForCleanup(Now, 4).IsEmpty);
    }

    [Fact]
    public void Boot_cleanup_sees_the_previous_session_after_a_failed_relaunch_rolls_back()
    {
        var old = CreateSession("old", "com.example.active") with { BootCount = 3 };
        var reservation = CreateSession("new", old.PackageName) with { BootCount = 4, PreviousSession = old };
        var state = HiddenAppSessionStoreState.Empty.StartOrReplace(old, Now).StartOrReplace(reservation, Now);

        var restored = state.CancelActive(reservation.SessionId);
        Assert.True(restored.HasSessionsFromEarlierBoot(4));
        var prepared = restored.PrepareForCleanup(Now, beforeBoot: 4);
        Assert.Equal(old, Assert.Single(prepared.PendingHides).Session);
        Assert.Null(prepared.ActiveSession);
    }

    [Fact]
    public void Boot_cleanup_preserves_a_new_active_session_when_an_older_package_still_needs_hiding()
    {
        var old = CreateSession("old", "com.example.old") with { BootCount = 3 };
        var current = CreateSession("new", "com.example.active") with { BootCount = 4 };
        var state = HiddenAppSessionStoreState.Empty.StartOrReplace(old, Now).StartOrReplace(current, Now);

        Assert.True(state.HasSessionsFromEarlierBoot(4));
        var prepared = state.PrepareForCleanup(Now, 4);
        Assert.Same(current, prepared.ActiveSession);
        Assert.Equal(old, Assert.Single(prepared.PendingHides).Session);
        Assert.False(prepared.ConfirmHidden(old.SessionId, Now).HasSessionsFromEarlierBoot(4));
    }

    [Fact]
    public void PrepareForScreenLock_moves_active_to_pending_without_dropping_existing_pending()
    {
        var active = CreateSession("session-active", "com.example.active");
        var pending = CreatePending("session-pending", "com.example.pending");
        var state = new HiddenAppSessionStoreState(active, [pending], []);

        var prepared = state.PrepareForCleanup(Now);

        Assert.Null(prepared.ActiveSession);
        Assert.Equal(2, prepared.PendingHides.Length);
        Assert.Contains(prepared.PendingHides, item => item.Session.SessionId == active.SessionId);
        Assert.Contains(prepared.PendingHides, item => item.Session.SessionId == pending.Session.SessionId);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 8)]
    [InlineData(5, 16)]
    [InlineData(6, 30)]
    [InlineData(7, 30)]
    public void GetDelay_uses_capped_exponential_backoff(int failedAttempts, int expectedSeconds)
    {
        var delay = HiddenAppHideRetryPolicy.GetDelay(failedAttempts);

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), delay);
    }

    private static HiddenAppPendingHideState CreatePending(string sessionId, string packageName)
    {
        return new HiddenAppPendingHideState(
            CreateSession(sessionId, packageName),
            "test",
            0,
            Now.ToUnixTimeMilliseconds());
    }

    private static HiddenAppSessionState CreateSession(string sessionId, string packageName)
    {
        return new HiddenAppSessionState(
            sessionId,
            packageName,
            packageName,
            42,
            Now.ToUnixTimeMilliseconds(),
            AndroidAppLaunchResult.CommandReceived(packageName, packageName));
    }
}
