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
