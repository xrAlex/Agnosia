using Agnosia.Android.Services;
using Xunit;

namespace Agnosia.Unit.Android.Services;

public sealed class HiddenAppUsageObservationReducerTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeMilliseconds(100000);
    private static HiddenAppUsageEvent Event(int seconds, int type, string package = "target", string activity = "Main")
        => new(Start.AddSeconds(seconds).ToUnixTimeMilliseconds(), type, package, activity);

    private static HiddenAppUsageEvent Chooser(int seconds) =>
        Event(seconds, 1, "com.android.intentresolver", "com.android.intentresolver.ChooserActivity");

    private static bool IsPlayStore(string package) => package == "com.android.vending";

    [Fact]
    public void Direct_system_share_keeps_first_start_across_batches_receiver_and_replay()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start, hasSystemIntentResolver: true);
        reducer.Reduce([Event(1, 1), Event(2, 2)]);
        var menu = reducer.Reduce([Chooser(3)]);
        Assert.False(menu.ConfirmedInactive);
        Assert.False(menu.IsSystemDelegatedFlow);
        Assert.Equal(Chooser(3).Timestamp, reducer.ShareStartedAtUnixTimeMilliseconds);

        var receiver = reducer.Reduce([Chooser(3), Chooser(5), Event(6, 1, "receiver"), Event(7, 23)]);
        Assert.True(receiver.ConfirmedInactive);
        Assert.Equal(Chooser(3).Timestamp, reducer.ShareStartedAtUnixTimeMilliseconds);
        reducer.Reduce([Event(1, 1), Event(2, 2), Chooser(3), Chooser(50)]);
        Assert.Equal(Chooser(3).Timestamp, reducer.ShareStartedAtUnixTimeMilliseconds);

        reducer.Reduce([Event(51, 1)]);
        Assert.Null(reducer.ShareStartedAtUnixTimeMilliseconds);
        reducer.Reduce([Event(52, 2), Event(53, 1, "android", "com.android.internal.app.ChooserActivity")]);
        Assert.Equal(Event(53, 1).Timestamp, reducer.ShareStartedAtUnixTimeMilliseconds);
    }

    [Fact]
    public void Unrelated_foreground_resolver_lookalike_or_stale_pause_does_not_start_a_share()
    {
        var untrusted = new HiddenAppUsageObservationReducer("target", Start, hasSystemIntentResolver: false);
        untrusted.Reduce([Event(1, 1), Event(2, 2), Chooser(3)]);
        Assert.Null(untrusted.ShareStartedAtUnixTimeMilliseconds);

        foreach (var events in new HiddenAppUsageEvent[][]
                 {
                     [Event(2, 2), Chooser(3)],
                     [Event(1, 1), Chooser(2)],
                     [Event(1, 1), Event(2, 2), Event(3, 1, "unrelated"), Chooser(4)],
                     [Event(1, 1), Event(2, 2), Chooser(6)],
                     [Event(1, 1), Event(2, 2), Event(3, 1, "android", "com.android.internal.app.ResolverActivity")],
                     [Event(1, 1), Event(2, 2), Event(3, 1, "other", Chooser(3).ClassName!)]
                 })
        {
            var reducer = new HiddenAppUsageObservationReducer("target", Start, hasSystemIntentResolver: true);
            reducer.Reduce(events);
            Assert.Null(reducer.ShareStartedAtUnixTimeMilliseconds);
        }
    }

    [Fact]
    public void Process_restart_retains_original_share_but_profile_stop_and_new_launch_cancel_it()
    {
        var share = Chooser(3).Timestamp;
        HiddenAppUsageEvent[] batch = [Event(1, 1), Event(2, 2), Chooser(3), Event(4, 23)];
        var restored = new HiddenAppUsageSession("target", Start, restoredShareStartedAt: share, hasSystemIntentResolver: true);
        restored.Observe([], Start.AddSeconds(5));
        Assert.Equal(share, restored.ShareStartedAtUnixTimeMilliseconds);
        restored.Observe(batch, Start.AddSeconds(6));
        Assert.Equal(share, restored.ShareStartedAtUnixTimeMilliseconds);
        restored.Observe([Event(7, 1)], Start.AddSeconds(8));
        Assert.Null(restored.ShareStartedAtUnixTimeMilliseconds);

        var paused = new HiddenAppUsageSession("target", Start, Start.AddSeconds(5), share, hasSystemIntentResolver: true);
        paused.Observe(batch, Start.AddSeconds(8));
        Assert.Null(paused.ShareStartedAtUnixTimeMilliseconds);
        var next = new HiddenAppUsageSession("target", Start.AddSeconds(5), hasSystemIntentResolver: true);
        next.Observe(batch, Start.AddSeconds(8));
        Assert.Null(next.ShareStartedAtUnixTimeMilliseconds);
    }

    [Theory]
    [InlineData(2, 3)]
    [InlineData(3, 2)]
    public void Only_an_accepted_share_uses_the_first_stop_when_replaying_a_late_destroy(int stop, int menu)
    {
        var delay = new ShareFreezeDelay(Chooser(menu).Timestamp, 75_000);
        var restored = new HiddenAppUsageSession("target", Start, restoredShareStartedAt: delay.StartedAtUnixTimeMilliseconds,
            hasSystemIntentResolver: true);
        var result = restored.Observe([Event(0, 1), Event(1, 2), Chooser(menu), Event(stop, 23), Event(menu + 59, 24)],
            Start.AddSeconds(menu + 60));
        Assert.Equal(Start.AddSeconds(menu + 59), result.InactiveSince);
        Assert.Same(result, restored.ApplyShareTiming(result, null));
        Assert.Same(result, restored.ApplyShareTiming(result, new ShareFreezeDelay(Chooser(9).Timestamp, 90_000)));
        Assert.Equal(Start.AddSeconds(stop), restored.ApplyShareTiming(result, delay).InactiveSince);
        var next = restored.Observe([Event(65, 1), Event(66, 2), Event(67, 23)], Start.AddSeconds(68));
        Assert.Equal(Start.AddSeconds(67), restored.ApplyShareTiming(next, delay).InactiveSince);
    }

    [Fact]
    public void Disabled_share_keeps_the_ordinary_stop_timestamp_even_when_the_chooser_is_recognized()
    {
        var usage = new HiddenAppUsageSession("target", Start, hasSystemIntentResolver: true);
        var result = usage.Observe([Event(0, 1), Event(1, 2), Chooser(2), Event(3, 23), Event(7, 24)],
            Start.AddSeconds(8));
        var delay = ShareFreezeDelay.Resolve(null, usage.ShareStartedAtUnixTimeMilliseconds, false, 0,
            Start.AddSeconds(8).ToUnixTimeMilliseconds(), 18_000);
        Assert.Null(delay);
        Assert.Equal(Start.AddSeconds(7), usage.ApplyShareTiming(result, delay).InactiveSince);
    }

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

    [Theory]
    [InlineData(23)]
    [InlineData(24)]
    public void Old_instance_stopping_after_another_instance_of_the_same_class_resumes_is_not_an_exit(int stopType)
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        // Nothing A063: pause A, resume B, stop A. Both instances report the same class.
        var pause = Event(3, 2);
        var resume = Event(3, 1) with { Timestamp = pause.Timestamp + 15 };
        var oldStop = Event(3, stopType) with { Timestamp = pause.Timestamp + 550 };
        reducer.Reduce([Event(1, 1), pause]);
        var nested = reducer.Reduce([pause, resume, oldStop]);

        Assert.True(nested.IsForeground);
        Assert.False(nested.ConfirmedInactive);
        Assert.Null(nested.InactiveSince);
        Assert.Equal(nested, reducer.Reduce([resume, oldStop]));
        Assert.Equal(nested, reducer.Reduce([]));

        Assert.False(reducer.Reduce([Event(20, 2)]).ConfirmedInactive);
        var home = reducer.Reduce([Event(21, 23)]);
        Assert.True(home.ConfirmedInactive);
        Assert.Equal(Start.AddSeconds(21), home.InactiveSince);
    }

    [Fact]
    public void Returning_back_through_nested_instances_protects_only_the_resumed_screen()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        HiddenAppUsageEvent[] batch =
        [
            Event(1, 1), Event(2, 2), Event(3, 1), Event(4, 23),
            Event(20, 2), Event(21, 1), Event(22, 23), Event(23, 24)
        ];
        Assert.True(reducer.Reduce(batch).IsForeground);
        Assert.True(reducer.Reduce(batch).IsForeground);
        Assert.True(reducer.Reduce([Event(30, 2), Event(31, 23)]).ConfirmedInactive);
    }

    [Fact]
    public void A_previous_stop_before_the_new_resume_does_not_mask_a_fresh_stop()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        var result = reducer.Reduce([Event(1, 1), Event(2, 2), Event(3, 23), Event(4, 1), Event(5, 23)]);
        Assert.True(result.ConfirmedInactive);
        Assert.Equal(Start.AddSeconds(5), result.InactiveSince);
    }

    [Fact]
    public void Replayed_pause_at_the_same_millisecond_as_the_new_resume_belongs_to_the_previous_instance()
    {
        var usage = new HiddenAppUsageSession("target", Start);
        var pause = Event(2, 2);
        var resume = Event(2, 1);
        var stop = Event(2, 23) with { Timestamp = pause.Timestamp + 1 };
        var nested = usage.Observe([Event(1, 1), pause, resume, stop], Start.AddSeconds(3));
        Assert.True(nested.IsForeground);
        Assert.Equal(pause.Timestamp, usage.GetQueryBegin(Start.AddSeconds(3)));
        Assert.Equal(nested, usage.Observe([pause, resume, stop], Start.AddSeconds(4)));
        Assert.True(usage.Observe([Event(5, 2), Event(6, 23)], Start.AddSeconds(7)).ConfirmedInactive);
    }

    [Theory]
    [InlineData("Main")]
    [InlineData("Second")]
    public void An_old_window_stopping_behind_a_dialog_does_not_prove_that_the_new_window_stopped(string nested)
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        var dialog = reducer.Reduce([
            Event(1, 1), Event(2, 2), Event(3, 1, activity: nested),
            Event(4, 2, activity: nested), Event(5, 1, "overlay"), Event(6, 23)
        ]);
        Assert.False(dialog.ConfirmedInactive);
        Assert.Null(dialog.InactiveSince);
        Assert.Equal(dialog, reducer.Reduce([Event(6, 23)]));
        Assert.Equal(Start.AddSeconds(7), reducer.Reduce([Event(7, 23, activity: nested)]).InactiveSince);
    }

    [Fact]
    public void A_stop_already_accounted_for_does_not_protect_a_later_exit_behind_a_dialog()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        reducer.Reduce([Event(1, 1), Event(2, 2), Event(3, 1), Event(4, 23)]);
        var stopped = reducer.Reduce([Event(5, 2), Event(5, 1, "overlay"), Event(6, 23)]);
        Assert.True(stopped.ConfirmedInactive);
        Assert.Equal(Start.AddSeconds(6), stopped.InactiveSince);
    }

    [Fact]
    public void Returning_from_an_overlay_after_a_late_instance_stop_allows_home_to_freeze_the_app()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        reducer.Reduce([Event(1, 1), Event(2, 2), Event(3, 1), Event(4, 2), Event(5, 1, "overlay"), Event(6, 23)]);
        var back = reducer.Reduce([Event(20, 2, "overlay"), Event(21, 1), Event(22, 23, "overlay")]);
        Assert.True(back.IsForeground);
        Assert.True(reducer.Reduce([Event(30, 2), Event(31, 23)]).ConfirmedInactive);
    }

    [Fact]
    public void Destruction_of_the_old_instance_is_not_a_second_stop_behind_a_dialog()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        reducer.Reduce([Event(1, 1), Event(2, 2), Event(3, 1), Event(3, 2), Event(4, 1, "overlay"), Event(4, 23)]);
        Assert.False(reducer.Reduce([Event(5, 24)]).ConfirmedInactive);
        var actualStop = reducer.Reduce([Event(8, 23)]);
        Assert.True(actualStop.ConfirmedInactive);
        Assert.Equal(Start.AddSeconds(8), actualStop.InactiveSince);
    }

    [Fact]
    public void Query_overlap_after_an_immediate_dialog_keeps_the_original_instance_transition()
    {
        var usage = new HiddenAppUsageSession("target", Start);
        var pause = Event(2, 2);
        var dialogTime = pause.Timestamp + 1;
        HiddenAppUsageEvent[] boundary =
        [
            pause, Event(2, 1), pause with { Timestamp = dialogTime },
            Event(2, 1, "overlay") with { Timestamp = dialogTime }
        ];
        usage.Observe([Event(1, 1), .. boundary], Start.AddSeconds(2).AddMilliseconds(300));
        Assert.Equal(pause.Timestamp, usage.GetQueryBegin(Start.AddSeconds(3)));
        var result = usage.Observe([.. boundary, Event(2, 23) with { Timestamp = pause.Timestamp + 600 }],
            Start.AddSeconds(3));
        Assert.False(result.ConfirmedInactive);
        Assert.True(usage.Observe([Event(10, 23)], Start.AddSeconds(11)).ConfirmedInactive);
    }

    [Fact]
    public void Returning_from_a_dialog_must_not_protect_a_stopped_app_with_a_missing_pause()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        reducer.Reduce([Event(1, 1), Event(2, 2), Event(3, 1, "com.android.permissioncontroller"), Event(4, 1)]);
        Assert.True(reducer.Reduce([Event(7, 23)]).ConfirmedInactive);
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

    [Theory]
    [InlineData("com.google.android.documentsui")]
    [InlineData("com.google.android.permissioncontroller")]
    [InlineData("com.google.android.gms")]
    public void Leaving_the_delegated_window_for_personal_home_ends_protection_without_a_work_launcher_event(string owner)
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        var open = reducer.Reduce([Event(1, 1), Event(2, 2), Event(3, 1, owner), Event(4, 23)]);
        Assert.False(open.ConfirmedInactive);
        Assert.False(reducer.Reduce([Event(20, 2, owner)]).ConfirmedInactive);
        var exited = reducer.Reduce([Event(21, 23, owner)]);

        Assert.False(exited.IsForeground);
        Assert.False(exited.IsSystemDelegatedFlow);
        Assert.True(exited.ConfirmedInactive);
        Assert.Equal(Start.AddSeconds(21), exited.InactiveSince);
        Assert.Equal(exited, reducer.Reduce([Event(21, 23, owner), Event(22, 24, owner)]));
    }

    [Fact]
    public void Stopping_a_system_dialog_does_not_prove_the_source_stopped()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        const string owner = "com.google.android.permissioncontroller";
        var result = reducer.Reduce([Event(1, 1), Event(2, 2), Event(3, 1, owner), Event(4, 23, owner)]);
        Assert.False(result.IsSystemDelegatedFlow);
        Assert.False(result.ConfirmedInactive);
        Assert.Null(result.InactiveSince);
    }

    [Fact]
    public void Direct_store_update_keeps_the_source_through_a_second_store_activity_and_back()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start, isSystemPackage: IsPlayStore);
        const string store = "com.android.vending";
        // Pizza_Pi on Nothing: the store opens its sign-in screen before the source stops.
        var batch = new[]
        {
            Event(1, 1), Event(3, 2), Event(3, 1, store), Event(3, 2, store),
            Event(4, 1, store, "SignIn"), Event(4, 23), Event(5, 23, store)
        };
        var open = reducer.Reduce(batch);
        Assert.True(open.IsSystemDelegatedFlow);
        Assert.False(open.ConfirmedInactive);
        Assert.Equal(open, reducer.Reduce([Event(5, 23, store)]));
        Assert.Equal(open, reducer.Reduce([]));
        var returned = reducer.Reduce([Event(45, 2, store, "SignIn"), Event(46, 1), Event(47, 23, store, "SignIn")]);
        Assert.True(returned.IsForeground);
        Assert.False(returned.IsSystemDelegatedFlow);
        Assert.Equal(Start.AddSeconds(50), reducer.Reduce([Event(49, 2), Event(50, 23)]).InactiveSince);
    }

    [Fact]
    public void Store_redirect_in_the_same_millisecond_survives_the_query_overlap()
    {
        var usage = new HiddenAppUsageSession("target", Start, isSystemPackage: IsPlayStore);
        const string store = "com.android.vending";
        var pause = Event(3, 2);
        HiddenAppUsageEvent[] boundary =
        [
            pause, Event(3, 1, store), Event(3, 2, store), Event(3, 1, store, "SignIn"),
            Event(3, 23) with { Timestamp = pause.Timestamp + 1 }
        ];
        var open = usage.Observe([Event(1, 1), .. boundary], Start.AddSeconds(4));
        Assert.True(open.IsSystemDelegatedFlow);
        Assert.Equal(open, usage.Observe(boundary, Start.AddSeconds(5)));
        var home = usage.Observe([Event(22, 2, store, "SignIn"), Event(23, 23, store, "SignIn")], Start.AddSeconds(24));
        Assert.True(home.ConfirmedInactive);
        Assert.Equal(Start.AddSeconds(23), home.InactiveSince);
    }

    [Fact]
    public void An_OEM_document_picker_protects_only_the_registered_activity_until_it_closes()
    {
        const string vendor = "vendor.files";
        var session = new HiddenAppUsageSession("target", Start,
            isDocumentPicker: (package, activity) => package == vendor && activity == "Pick");
        var open = session.Observe(
            [Event(1, 1), Event(2, 2), Event(3, 1, vendor, "Pick"), Event(4, 23)], Start.AddSeconds(5));
        Assert.True(open.IsSystemDelegatedFlow);
        Assert.False(open.ConfirmedInactive);
        var closed = session.Observe([Event(32, 2, vendor, "Pick"), Event(33, 23, vendor, "Pick")], Start.AddSeconds(34));
        Assert.True(closed.ConfirmedInactive);
        Assert.Equal(Start.AddSeconds(33), closed.InactiveSince);

        foreach (var other in new[]
                 {
                     Event(3, 1, vendor, "Browse"), Event(3, 1, vendor, "DocumentsActivity"), Event(3, 1, "other", "Pick")
                 })
        {
            var reducer = new HiddenAppUsageObservationReducer("target", Start,
                isSystemPackage: package => package == vendor,
                isDocumentPicker: (package, activity) => package == vendor && activity == "Pick");
            var visit = reducer.Reduce([Event(1, 1), Event(2, 2), other, Event(4, 23)]);
            Assert.True(visit.ConfirmedInactive);
            Assert.False(visit.IsSystemDelegatedFlow);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Reopening_the_picker_immediately_after_home_does_not_reuse_a_previous_pause(bool sameBatch)
    {
        const string vendor = "vendor.files";
        var reducer = new HiddenAppUsageObservationReducer("target", Start,
            isDocumentPicker: (package, activity) => package == vendor && activity == "Pick");
        HiddenAppUsageEvent[] firstVisit =
        [
            Event(1, 1), Event(2, 2), Event(3, 1, vendor, "Pick"), Event(4, 23),
            Event(5, 2, vendor, "Pick"), Event(6, 23, vendor, "Pick")
        ];
        if (!sameBatch) Assert.True(reducer.Reduce(firstVisit).ConfirmedInactive);
        var secondVisit = Event(7, 1, vendor, "Pick");
        var result = reducer.Reduce(sameBatch ? [.. firstVisit, secondVisit] : [secondVisit]);
        Assert.True(result.ConfirmedInactive);
        Assert.False(result.IsSystemDelegatedFlow);
        Assert.Equal(Start.AddSeconds(6), result.InactiveSince);
        Assert.Equal(result, reducer.Reduce([secondVisit]));
        Assert.True(reducer.Reduce([Event(8, 1), Event(9, 2), Event(10, 1, vendor, "Pick")]).IsSystemDelegatedFlow);
    }

    [Fact]
    public void Delayed_resume_of_the_source_after_home_can_start_a_new_picker_visit()
    {
        const string vendor = "vendor.files";
        var reducer = new HiddenAppUsageObservationReducer("target", Start,
            isDocumentPicker: (package, activity) => package == vendor && activity == "Pick");
        reducer.Reduce([
            Event(1, 1), Event(2, 2), Event(3, 1, vendor, "Pick"), Event(4, 23),
            Event(5, 2, vendor, "Pick"), Event(6, 23, vendor, "Pick")
        ]);
        var picker = Event(9, 1, vendor, "Pick");
        Assert.True(reducer.Reduce([picker]).ConfirmedInactive);
        var resume = Event(9, 1) with { Timestamp = picker.Timestamp - 1 };
        var pause = resume with { Type = 2 };
        var stop = resume with { Type = 23, Timestamp = picker.Timestamp + 1 };
        var current = reducer.Reduce([resume, pause, picker, stop]);
        Assert.True(current.IsSystemDelegatedFlow);
        Assert.False(current.ConfirmedInactive);
    }

    [Fact]
    public void An_OEM_picker_can_open_an_internal_screen_but_cannot_resume_after_home_as_a_file_manager()
    {
        const string vendor = "vendor.files";
        var reducer = new HiddenAppUsageObservationReducer("target", Start,
            isDocumentPicker: (package, activity) => package == vendor && activity == "Pick");
        reducer.Reduce([Event(1, 1), Event(2, 2), Event(3, 1, vendor, "Pick"), Event(4, 23)]);
        var details = reducer.Reduce(
            [Event(30, 2, vendor, "Pick"), Event(31, 1, vendor, "Details"), Event(32, 23, vendor, "Pick")]);
        Assert.True(details.IsSystemDelegatedFlow);
        Assert.False(details.ConfirmedInactive);
        var home = reducer.Reduce([Event(45, 2, vendor, "Details"), Event(46, 23, vendor, "Details")]);
        Assert.Equal(Start.AddSeconds(46), home.InactiveSince);
        var browse = reducer.Reduce([Event(47, 1, vendor, "Browse")]);
        Assert.True(browse.ConfirmedInactive);
        Assert.False(browse.IsSystemDelegatedFlow);
    }

    [Fact]
    public void Navigating_inside_the_system_picker_does_not_expire_its_delegation()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        const string picker = "com.android.documentsui";
        reducer.Reduce([Event(1, 1), Event(2, 2), Event(3, 1, picker), Event(4, 23)]);
        var detail = reducer.Reduce([Event(40, 2, picker), Event(41, 1, picker, "Details"), Event(42, 23, picker)]);
        Assert.True(detail.IsSystemDelegatedFlow);
        Assert.False(detail.ConfirmedInactive);
        var exited = reducer.Reduce([Event(50, 2, picker, "Details"), Event(51, 23, picker, "Details")]);
        Assert.True(exited.ConfirmedInactive);
        Assert.Equal(Start.AddSeconds(51), exited.InactiveSince);
    }

    [Theory]
    [InlineData("com.android.vending", "com.google.android.gms")]
    [InlineData("com.google.android.documentsui", "com.android.permissioncontroller")]
    public void Returning_from_a_system_prompt_to_an_existing_delegated_screen_preserves_it(
        string owner, string prompt)
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start, isSystemPackage: p => p == owner || p == prompt);
        reducer.Reduce([Event(1, 1), Event(2, 2), Event(3, 1, owner), Event(4, 23)]);
        var login = reducer.Reduce([Event(30, 2, owner), Event(31, 1, prompt), Event(32, 23, owner)]);
        Assert.False(login.ConfirmedInactive);
        var back = reducer.Reduce([Event(45, 2, prompt), Event(46, 1, owner), Event(47, 23, prompt)]);
        Assert.True(back.IsSystemDelegatedFlow);
        Assert.False(back.ConfirmedInactive);
        var home = reducer.Reduce([Event(60, 2, owner), Event(61, 23, owner)]);
        Assert.True(home.ConfirmedInactive);
        Assert.Equal(Start.AddSeconds(61), home.InactiveSince);
    }

    [Theory]
    [InlineData("com.google.android.gms", true)]
    [InlineData("unrelated", false)]
    public void A_store_reopened_after_home_or_an_unrelated_application_is_a_new_visit(
        string intermediate, bool home)
    {
        const string store = "com.android.vending";
        var reducer = new HiddenAppUsageObservationReducer("target", Start, isSystemPackage: p => p == store || p == "com.google.android.gms");
        reducer.Reduce([Event(1, 1), Event(2, 2), Event(3, 1, store), Event(4, 23)]);
        reducer.Reduce([Event(30, 2, store), Event(31, 1, intermediate), Event(32, 23, store)]);
        reducer.Reduce([Event(40, 2, intermediate)]);
        if (home) reducer.Reduce([Event(41, 23, intermediate)]);
        var visit = reducer.Reduce([Event(43, 1, store)]);
        Assert.False(visit.IsSystemDelegatedFlow);
        Assert.True(visit.ConfirmedInactive);
    }

    [Fact]
    public void A_user_application_named_like_a_permission_dialog_is_not_a_system_window()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        var app = reducer.Reduce([Event(1, 1), Event(2, 2), Event(3, 1, "sample", "PermissionIntro"), Event(4, 23)]);
        Assert.True(app.ConfirmedInactive);
        Assert.False(app.IsSystemDelegatedFlow);
    }

    [Fact]
    public void A_verified_system_permission_screen_from_another_vendor_is_still_protected()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start, isSystemPackage: p => p == "vendor");
        var dialog = reducer.Reduce([Event(1, 1), Event(2, 2), Event(3, 1, "vendor", "GrantPermissions"), Event(4, 23)]);
        Assert.True(dialog.IsSystemDelegatedFlow);
        Assert.False(dialog.ConfirmedInactive);
    }

    [Fact]
    public void The_play_store_package_name_alone_does_not_grant_protection()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start, isSystemPackage: _ => false);
        var other = reducer.Reduce([Event(1, 1), Event(2, 2), Event(3, 1, "com.android.vending"), Event(4, 23)]);
        Assert.True(other.ConfirmedInactive);
        Assert.False(other.IsSystemDelegatedFlow);
    }

    [Fact]
    public void Store_opened_after_leaving_the_source_or_from_a_chooser_does_not_hold_the_session()
    {
        var store = Event(5, 1, "com.android.vending");
        foreach (var events in new HiddenAppUsageEvent[][]
                 {
                     [Event(1, 1), Event(2, 2), Event(3, 23), store],
                     [Event(0, 1), Event(1, 2), store, Event(6, 23)],
                     [Event(1, 1), store, Event(6, 23)],
                     [Event(1, 1), Event(2, 2), Chooser(3), store, Event(6, 23)],
                     [Event(1, 1), Event(2, 2), Event(3, 1, "launcher"), store, Event(6, 23)]
                 })
        {
            var reducer = new HiddenAppUsageObservationReducer("target", Start, hasSystemIntentResolver: true,
                isSystemPackage: IsPlayStore);
            Assert.True(reducer.Reduce(events).ConfirmedInactive);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Leaving_store_for_another_work_app_counts_time_from_the_end_of_the_store_window(bool stopFirst)
    {
        const string store = "com.android.vending";
        var reducer = new HiddenAppUsageObservationReducer("target", Start, isSystemPackage: IsPlayStore);
        reducer.Reduce([Event(1, 1), Event(2, 2), Event(3, 1, store), Event(4, 23)]);
        var stop = Event(stopFirst ? 41 : 42, 23, store);
        var successor = Event(stopFirst ? 42 : 41, 1, "other");
        var left = reducer.Reduce([Event(40, 2, store), stop, successor]);
        Assert.True(left.ConfirmedInactive);
        Assert.Equal(Start.AddSeconds(41), left.InactiveSince);
        Assert.Equal(left, reducer.Reduce([stop, successor]));
        Assert.True(reducer.Reduce([Event(43, 1)]).IsForeground);
    }

    [Fact]
    public void A_class_name_alone_does_not_protect_the_next_screen_of_a_third_party_app()
    {
        var reducer = new HiddenAppUsageObservationReducer("target", Start);
        var nextScreen = reducer.Reduce([
            Event(1, 1), Event(2, 2), Event(3, 1, "sample", "PermissionIntro"), Event(4, 23),
            Event(30, 2, "sample", "PermissionIntro"), Event(31, 1, "sample")
        ]);
        Assert.True(nextScreen.ConfirmedInactive);
        Assert.False(nextScreen.IsSystemDelegatedFlow);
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
