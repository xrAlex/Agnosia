using Agnosia.Android.Services;
using Xunit;

namespace Agnosia.Unit.Android.Services;

public sealed class HiddenAppUsageObservationReducerTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeMilliseconds(100000);
    private static HiddenAppUsageEvent Event(int seconds, int type, string package = "target", string activity = "Main")
        => new(Start.AddSeconds(seconds).ToUnixTimeMilliseconds(), type, package, activity);

    [Fact]
    public void Late_usage_query_from_replaced_monitor_cannot_move_new_monitor_cursor_or_report_old_stop()
    {
        var previous = new HiddenAppUsageSession("old", Start);
        previous.Observe([Event(1, 1, "old")], Start.AddSeconds(2));
        var current = new HiddenAppUsageSession("target", Start.AddSeconds(5));
        var now = Start.AddSeconds(9);

        // The previous Android query finishes after the replacement starts.
        previous.Observe([Event(4, 23, "old"), Event(8, 1, "launcher")], now);
        Assert.True(previous.LastObservation!.ConfirmedInactive);
        Assert.Equal(Start.AddSeconds(3).ToUnixTimeMilliseconds(), current.GetQueryBegin(now));
        Assert.Null(current.LastObservation);
        var initial = current.Observe([Event(4, 23, "old")], now);
        Assert.False(initial.SawTargetForeground);
        Assert.False(initial.ConfirmedInactive);
        Assert.Null(initial.InactiveSince);
        Assert.True(current.Observe([Event(6, 1)], now).IsForeground);
        Assert.Equal(Event(6, 1).Timestamp - 1, current.GetQueryBegin(now));
        Assert.Equal(Event(8, 1).Timestamp - 1, previous.GetQueryBegin(now));
    }

    [Fact]
    public void Restored_monitor_of_same_package_starts_fresh_and_bounds_its_lookback()
    {
        var previous = new HiddenAppUsageSession("target", Start);
        var now = Start.AddMinutes(30);
        previous.Observe([Event(1780, 23)], now);
        var restored = new HiddenAppUsageSession("target", Start);
        Assert.Equal(now.AddMinutes(-10).ToUnixTimeMilliseconds(), restored.GetQueryBegin(now));
        Assert.False(restored.Observe([], now).ConfirmedInactive);
        Assert.Equal(now.AddSeconds(-1).ToUnixTimeMilliseconds(), restored.GetQueryBegin(now));
        Assert.True(previous.LastObservation!.ConfirmedInactive);
    }

    [Fact]
    public void Profile_stop_remains_evidence_after_a_long_pause_without_querying_unbounded_history()
    {
        var now = Start.AddHours(6);
        var stoppedAt = Start.AddSeconds(4);
        var restored = new HiddenAppUsageSession("target", Start, stoppedAt);
        Assert.Equal(now.AddMinutes(-10).ToUnixTimeMilliseconds(), restored.GetQueryBegin(now));

        var result = restored.Observe([], now);

        Assert.True(result.ConfirmedInactive);
        Assert.Equal(now, result.InactiveSince);
        Assert.False(result.SawTargetForeground);
        Assert.Equal(now, restored.Observe([], now.AddSeconds(3)).InactiveSince);
        var late = new HiddenAppUsageEvent(now.AddSeconds(-8).ToUnixTimeMilliseconds(), 1, "target", "Main");
        Assert.True(restored.GetQueryBegin(now.AddSeconds(4)) <= late.Timestamp);
        var resumed = restored.Observe([late], now.AddSeconds(4));
        Assert.True(resumed.IsForeground);
        Assert.False(restored.Observe([], now.AddSeconds(12)).ConfirmedInactive);
    }

    [Fact]
    public void Profile_stop_ends_delegated_ui_but_a_later_activity_or_launch_supersedes_it()
    {
        var stop = Start.AddSeconds(4);
        var restored = new HiddenAppUsageSession("target", Start, stop);
        var now = Start.AddSeconds(5);
        var beforePause = restored.Observe([Event(1, 1), Event(2, 2), Event(3, 1, "com.android.settings")], now);
        Assert.False(beforePause.IsSystemDelegatedFlow);
        Assert.True(beforePause.ConfirmedInactive);
        Assert.Equal(now, beforePause.InactiveSince);
        Assert.True(restored.Observe([Event(5, 1)], now.AddSeconds(1)).IsForeground);
        Assert.False(restored.Observe([], now.AddSeconds(2)).ConfirmedInactive);
        Assert.Equal(Start.AddSeconds(8), restored.Observe([Event(8, 23)], now.AddSeconds(4)).InactiveSince);
        Assert.False(new HiddenAppUsageSession("target", stop, stop).Observe([], now).ConfirmedInactive);
        Assert.False(new HiddenAppUsageSession("target", now, stop).Observe([], now).ConfirmedInactive);
        Assert.False(new HiddenAppUsageSession("target", Start, now.AddHours(1)).Observe([], now).ConfirmedInactive);
    }

    [Fact]
    public void Profile_restart_does_not_immediately_freeze_on_old_stop_evidence()
    {
        var stop = Start.AddSeconds(4);
        var restored = new HiddenAppUsageSession("target", Start, stop);
        var now = Start.AddSeconds(40);
        var result = restored.Observe([Event(1, 1), Event(2, 23)], now);
        Assert.True(result.ConfirmedInactive);
        Assert.Equal(now, result.InactiveSince);
        Assert.Equal(stop.ToUnixTimeMilliseconds(), restored.GetQueryBegin(now.AddSeconds(1)));
        Assert.True(restored.Observe([Event(33, 1)], now.AddSeconds(2)).IsForeground);
        Assert.Equal(Start.AddSeconds(43), restored.Observe([Event(43, 23)], now.AddSeconds(4)).InactiveSince);
    }

    [Fact]
    public void Fresh_stop_without_resume_confirms_inactivity_and_duplicates_preserve_timestamp()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        var observation = reducer.Reduce([Event(3, 23)]);
        Assert.True(observation.ConfirmedInactive);
        Assert.False(observation.SawTargetForeground);
        Assert.Equal(Start.AddSeconds(3), observation.InactiveSince);
        Assert.Equal(observation, reducer.Reduce([Event(3, 23)]));
        Assert.Equal(observation, reducer.Reduce([]));
    }

    [Fact]
    public void Old_events_foreign_packages_pause_and_unavailable_access_do_not_confirm_inactivity()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        Assert.False(reducer.Reduce([Event(-1, 23), Event(3, 23, "other")]).ConfirmedInactive);
        Assert.False(reducer.Reduce([Event(4, 2)]).ConfirmedInactive);
        reducer.Reduce([Event(5, 23)]);
        Assert.False(reducer.Reduce(null).ConfirmedInactive);
        Assert.False(new HiddenAppUsageObservationReducer("target", Start.AddSeconds(10))
            .Reduce([Event(5, 23)]).ConfirmedInactive);
    }

    [Fact]
    public void Delivery_order_does_not_override_a_newer_resume()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        Assert.True(reducer.Reduce([Event(5, 1), Event(3, 23)]).IsForeground);
        Assert.True(reducer.Reduce([Event(2, 2)]).IsForeground);
        Assert.False(reducer.Reduce([Event(6, 23)]).IsForeground);
    }

    [Fact]
    public void Old_activity_stop_does_not_hide_new_activity()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        var observation = reducer.Reduce([Event(1, 1), Event(2, 1, activity: "Second"), Event(3, 23)]);
        Assert.True(observation.IsForeground);
        Assert.False(observation.ConfirmedInactive);
    }

    [Fact]
    public void Delegated_flow_and_system_dialog_hold_session_until_successor()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        var delegated = reducer.Reduce([Event(1, 1), Event(2, 23), Event(3, 1, "com.android.settings")]);
        Assert.True(delegated.IsSystemDelegatedFlow);
        Assert.False(delegated.ConfirmedInactive);
        var exited = reducer.Reduce([Event(8, 1, "launcher")]);
        Assert.True(exited.ConfirmedInactive);
        Assert.Equal(Start.AddSeconds(2), exited.InactiveSince);
        var dialog = reducer.Reduce([Event(9, 1, "com.android.permissioncontroller")]);
        Assert.False(dialog.ConfirmedInactive);
    }

    [Fact]
    public void Stop_after_delegated_activity_resume_preserves_delegation()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        Assert.True(reducer.Reduce([Event(1, 1), Event(2, 2), Event(3, 1, "com.android.settings")]).IsSystemDelegatedFlow);
        Assert.True(reducer.Reduce([Event(4, 23)]).IsSystemDelegatedFlow);
        Assert.True(reducer.Reduce([Event(5, 1, "launcher")]).ConfirmedInactive);
        var oneQuery = new HiddenAppUsageObservationReducer("target", Start);
        Assert.True(oneQuery.Reduce([Event(1, 1), Event(2, 2), Event(3, 1, "com.android.settings"), Event(4, 23)])
            .IsSystemDelegatedFlow);
    }

    [Fact]
    public void Stops_of_both_activities_confirm_inactivity_in_either_order()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        reducer.Reduce([Event(1, 1), Event(2, 1, activity: "Second")]);
        reducer.Reduce([Event(3, 23, activity: "Second")]);
        Assert.True(reducer.Reduce([Event(4, 23)]).ConfirmedInactive);
        var delayed = new HiddenAppUsageObservationReducer("target", Start);
        delayed.Reduce([Event(3, 23, activity: "Second"), Event(4, 23)]);
        Assert.True(delayed.Reduce([Event(2, 1, activity: "Second")]).ConfirmedInactive);
    }

    [Fact]
    public void Late_pause_preserves_known_system_delegation()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        reducer.Reduce([Event(1, 1), Event(3, 1, "com.android.settings"), Event(4, 23)]);
        Assert.True(reducer.Reduce([Event(2, 2)]).IsSystemDelegatedFlow);
    }
}
