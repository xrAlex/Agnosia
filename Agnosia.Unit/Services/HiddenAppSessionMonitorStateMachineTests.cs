using Agnosia.Android.Services;
using Agnosia.Services;
using Xunit;

namespace Agnosia.Unit.Services;

public sealed class HiddenAppSessionMonitorStateMachineTests
{
    private static readonly DateTimeOffset StartedAt =
        new(2026, 5, 21, 10, 0, 0, TimeSpan.Zero);

    // Проверяет авто-скрытие после foreground-сессии и выдержанной задержки inactive.
    [Fact]
    public void MoveNext_completes_after_user_used_hidden_app_and_background_delay_elapsed()
    {
        var stateMachine = CreateStateMachine();

        var foreground = stateMachine.MoveNext(
            StartedAt.AddSeconds(1),
            true,
            TargetForeground());
        Assert.Equal(HiddenAppSessionTransitionAction.KeepAlive, foreground.Action);
        Assert.Equal(HiddenAppSessionMonitorPhase.TargetForegroundOrDelegated, foreground.Phase);
        Assert.True(foreground.TargetForegroundFirstSeen);

        var inactiveSince = StartedAt.AddSeconds(3);
        var pending = stateMachine.MoveNext(
            inactiveSince,
            true,
            ConfirmedInactive(inactiveSince));
        Assert.Equal(HiddenAppSessionTransitionAction.KeepAlive, pending.Action);
        Assert.Equal(HiddenAppSessionMonitorPhase.InactiveCandidate, pending.Phase);
        Assert.Equal("confirmed_inactivity_delay_pending", pending.DecisionReason);

        var completed = stateMachine.MoveNext(
            inactiveSince.AddSeconds(10),
            true,
            ConfirmedInactive(inactiveSince));

        Assert.Equal(HiddenAppSessionTransitionAction.Complete, completed.Action);
        Assert.Equal(HiddenAppSessionMonitorPhase.Completed, completed.Phase);
        Assert.Equal(HiddenAppSessionCompletionKind.ConfirmedInvisible, completed.CompletionKind);
        Assert.Equal("user_backgrounded_or_closed", completed.CompletionReason);
        Assert.Equal("confirmed_inactivity_delay_elapsed", completed.DecisionReason);
        Assert.Equal(TimeSpan.FromSeconds(10), completed.InactiveFor);
    }

    [Fact]
    public void MoveNext_completes_from_confirmed_current_session_stop_without_resume()
    {
        var stateMachine = CreateStateMachine();
        var inactiveSince = StartedAt.AddSeconds(1);

        var pending = stateMachine.MoveNext(inactiveSince, true,
            ConfirmedInactive(inactiveSince, sawTargetForeground: false));
        Assert.Equal(HiddenAppSessionMonitorPhase.InactiveCandidate, pending.Phase);
        var transition = stateMachine.MoveNext(
            inactiveSince.AddSeconds(10),
            true,
            ConfirmedInactive(inactiveSince, sawTargetForeground: false));

        Assert.Equal(HiddenAppSessionTransitionAction.Complete, transition.Action);
        Assert.False(transition.TargetForegroundFirstSeen);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(null)]
    public void MoveNext_rejects_inactivity_without_current_session_timestamp(int? seconds)
    {
        var observation = new SessionObservation(false, null, true,
            seconds is { } value ? StartedAt.AddSeconds(value) : null, false, false);
        var result = CreateStateMachine().MoveNext(StartedAt.AddMinutes(1), true, observation);
        Assert.Equal(HiddenAppSessionTransitionAction.KeepAlive, result.Action);
    }

    // Проверяет сброс таймера авто-скрытия при возврате пользователя в target-приложение.
    [Fact]
    public void MoveNext_resets_pending_hide_when_target_returns_to_foreground()
    {
        var stateMachine = CreateStateMachine();
        stateMachine.MoveNext(StartedAt.AddSeconds(1), true, TargetForeground());
        var firstInactiveSince = StartedAt.AddSeconds(3);
        stateMachine.MoveNext(firstInactiveSince, true, ConfirmedInactive(firstInactiveSince));

        var foregroundAgain = stateMachine.MoveNext(
            StartedAt.AddSeconds(4),
            true,
            TargetForeground());

        Assert.Equal(HiddenAppSessionTransitionAction.KeepAlive, foregroundAgain.Action);
        Assert.Equal(HiddenAppSessionMonitorPhase.TargetForegroundOrDelegated, foregroundAgain.Phase);
        Assert.Equal(firstInactiveSince, foregroundAgain.ResetInactiveSince);

        var secondInactiveSince = StartedAt.AddSeconds(5);
        var pending = stateMachine.MoveNext(
            firstInactiveSince.AddSeconds(10),
            true,
            ConfirmedInactive(secondInactiveSince));

        Assert.Equal(HiddenAppSessionTransitionAction.KeepAlive, pending.Action);
        Assert.Equal(HiddenAppSessionMonitorPhase.InactiveCandidate, pending.Phase);
        Assert.Equal("confirmed_inactivity_delay_pending", pending.DecisionReason);
        Assert.Equal(TimeSpan.FromSeconds(8), pending.InactiveFor);
    }

    [Fact]
    public void Return_and_new_stop_between_polls_restart_the_delay_but_a_late_destroy_does_not()
    {
        var machine = CreateStateMachine();
        var reducer = new HiddenAppUsageObservationReducer("target", StartedAt);
        HiddenAppUsageEvent Event(int ms, int type) =>
            new(StartedAt.AddMilliseconds(ms).ToUnixTimeMilliseconds(), type, "target", "Main");
        machine.MoveNext(StartedAt.AddSeconds(2), true,
            reducer.Reduce([Event(100, 1), Event(800, 2), Event(1000, 23)]));
        var returned = reducer.Reduce([Event(10700, 1), Event(10800, 2), Event(10900, 23)]);
        var pending = machine.MoveNext(StartedAt.AddSeconds(11), true, returned);
        Assert.Equal(HiddenAppSessionTransitionAction.KeepAlive, pending.Action);
        Assert.Equal(TimeSpan.FromMilliseconds(100), pending.InactiveFor);
        var destroyed = reducer.Reduce([Event(19000, 24)]);
        var completed = machine.MoveNext(StartedAt.AddMilliseconds(20900), true, destroyed);
        Assert.Equal(HiddenAppSessionTransitionAction.Complete, completed.Action);
        Assert.Equal(TimeSpan.FromSeconds(10), completed.InactiveFor);
    }

    // Проверяет, что системный экран, открытый из target-приложения, продлевает сессию.
    [Fact]
    public void MoveNext_keeps_alive_for_system_delegated_flow_after_target_inactivity()
    {
        var stateMachine = CreateStateMachine();
        stateMachine.MoveNext(StartedAt.AddSeconds(1), true, TargetForeground());
        var inactiveSince = StartedAt.AddSeconds(2);
        stateMachine.MoveNext(inactiveSince.AddSeconds(9), true, ConfirmedInactive(inactiveSince));

        var delegated = stateMachine.MoveNext(
            inactiveSince.AddSeconds(10),
            true,
            SystemDelegatedFlow());

        Assert.Equal(HiddenAppSessionTransitionAction.KeepAlive, delegated.Action);
        Assert.Equal(HiddenAppSessionMonitorPhase.TargetForegroundOrDelegated, delegated.Phase);
        Assert.Equal("system_delegated_flow", delegated.DecisionReason);
        Assert.Equal(inactiveSince, delegated.ResetInactiveSince);
        Assert.Null(delegated.InactiveSince);
    }

    [Fact]
    public void Share_keeps_source_until_second_sixty_including_time_already_spent_in_background()
    {
        var machine = CreateStateMachine();
        var observation = ConfirmedInactive(StartedAt.AddSeconds(4));
        var pending = machine.MoveNext(StartedAt.AddSeconds(59), true, observation, TimeSpan.FromSeconds(1));
        Assert.Equal(HiddenAppSessionTransitionAction.KeepAlive, pending.Action);
        Assert.Equal(HiddenAppSessionMonitorPhase.Sharing, pending.Phase);
        Assert.Equal(TimeSpan.FromSeconds(1), pending.PollDelay);

        var end = machine.MoveNext(StartedAt.AddSeconds(60), true, observation);
        Assert.Equal(HiddenAppSessionTransitionAction.Complete, end.Action);
        Assert.Equal(TimeSpan.FromSeconds(56), end.InactiveFor);
    }

    [Fact]
    public void Interrupted_inactivity_during_a_share_does_not_count_toward_background_delay()
    {
        var machine = CreateStateMachine();
        var stopped = ConfirmedInactive(StartedAt.AddSeconds(4));
        machine.MoveNext(StartedAt.AddSeconds(15), true, stopped, TimeSpan.FromSeconds(45));
        var visible = new SessionObservation(false, "com.android.intentresolver", false, null, true, false);
        machine.MoveNext(StartedAt.AddSeconds(40), true, visible, TimeSpan.FromSeconds(20));
        var end = machine.MoveNext(StartedAt.AddSeconds(60), true, ConfirmedInactive(StartedAt.AddSeconds(59)));
        Assert.Equal(HiddenAppSessionTransitionAction.KeepAlive, end.Action);
        Assert.Equal(TimeSpan.FromSeconds(1), end.InactiveFor);
    }

    [Fact]
    public void Share_expiry_does_not_hide_a_visible_or_recently_backgrounded_source()
    {
        var machine = CreateStateMachine();
        var now = StartedAt.AddSeconds(60);
        var chooser = new SessionObservation(false, "com.android.intentresolver", false, null, true, false);
        Assert.Equal(HiddenAppSessionTransitionAction.KeepAlive, machine.MoveNext(now, true, chooser).Action);
        var late = ConfirmedInactive(StartedAt.AddSeconds(55));
        Assert.Equal(HiddenAppSessionTransitionAction.KeepAlive, machine.MoveNext(now, true, late).Action);
        Assert.Equal(HiddenAppSessionTransitionAction.Complete, machine.MoveNext(now.AddSeconds(5), true, late).Action);
    }

    [Fact]
    public void Screen_lock_still_freezes_during_share_and_foreground_takes_priority()
    {
        var machine = CreateStateMachine();
        var minute = TimeSpan.FromMinutes(1);
        var foreground = machine.MoveNext(StartedAt.AddSeconds(2), true, TargetForeground(), minute);
        Assert.Equal(HiddenAppSessionMonitorPhase.TargetForegroundOrDelegated, foreground.Phase);
        var locked = machine.MoveNext(StartedAt.AddSeconds(3), false, TargetForeground(), minute);
        Assert.Equal(HiddenAppSessionTransitionAction.Complete, locked.Action);
        Assert.Equal(HiddenAppSessionCompletionKind.Immediate, locked.CompletionKind);
    }

    private static HiddenAppSessionMonitorStateMachine CreateStateMachine()
    {
        return new HiddenAppSessionMonitorStateMachine(
            StartedAt,
            TimeSpan.FromSeconds(45),
            TimeSpan.FromSeconds(45),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromMilliseconds(500),
            TimeSpan.FromMilliseconds(1500),
            TimeSpan.FromSeconds(3));
    }

    private static SessionObservation TargetForeground()
    {
        return new SessionObservation(
            true,
            "com.example.hidden",
            false,
            null,
            true,
            false);
    }

    private static SessionObservation ConfirmedInactive(
        DateTimeOffset inactiveSince,
        bool sawTargetForeground = true)
    {
        return new SessionObservation(
            false,
            "com.example.launcher",
            true,
            inactiveSince,
            sawTargetForeground,
            false);
    }

    private static SessionObservation SystemDelegatedFlow()
    {
        return new SessionObservation(
            false,
            "com.android.settings",
            false,
            null,
            true,
            true);
    }
}
