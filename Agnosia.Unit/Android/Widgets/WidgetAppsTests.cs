using Agnosia.Android.Api.Platform;
using Agnosia.Android.Commands;
using Agnosia.Android.Commands.Handlers;
using Agnosia.Android.Widgets;
using Agnosia.Models;
using Xunit;

namespace Agnosia.Unit.Android.Widgets;

public sealed class WidgetAppsTests
{
    private static WidgetSnapshot Catalog() => new(212, [
        new WidgetApp("a", "Alpha", WidgetStatus.AndroidManaged),
        new WidgetApp("b", "Beta", WidgetStatus.Isolated, "active", 12),
        new WidgetApp("c", "Charlie", WidgetStatus.Frozen),
        new WidgetApp("d", "Delta", WidgetStatus.Pending),
        new WidgetApp("e", "Echo", WidgetStatus.HideFailed)
    ]);

    [Fact]
    public void Hide_result_applies_once_to_its_launch_and_preserves_the_previous_page()
    {
        var before = Catalog();
        var failure = new WidgetHideResult(212, "b", "active", false);
        var failed = before.ApplyHideResult(failure);
        Assert.Equal(WidgetStatus.Isolated, before.Apps[1].Status);
        Assert.Equal(WidgetStatus.HideFailed, failed.Apps[1].Status);
        Assert.Equal("active", failed.Apps[1].LaunchId);
        Assert.Same(failed, failed.ApplyHideResult(failure));
        var success = failure with { Hidden = true };
        var frozen = failed.ApplyHideResult(success);
        Assert.Equal(WidgetStatus.HideFailed, failed.Apps[1].Status);
        Assert.Equal(WidgetStatus.Frozen, frozen.Apps[1].Status);
        Assert.Null(frozen.Apps[1].LaunchId);
        Assert.Same(frozen, frozen.ApplyHideResult(success));
        Assert.Same(frozen, frozen.ApplyHideResult(failure));
        Assert.Same(before.Apps[2], frozen.Apps[2]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Hide_result_does_not_replace_other_profiles_sessions_or_unknown_launches(bool hidden)
    {
        var snapshot = Catalog();
        var result = new WidgetHideResult(212, "b", "active", hidden);
        Assert.Same(snapshot, snapshot.ApplyHideResult(result with { ProfileSerial = 214 }));
        Assert.Same(snapshot, snapshot.ApplyHideResult(result with { Package = "d" }));
        Assert.Same(snapshot, snapshot.ApplyHideResult(result with { LaunchId = "old" }));
        Assert.Same(snapshot, snapshot.ApplyHideResult(result with { LaunchId = "" }));
        snapshot.Apps[1] = snapshot.Apps[1].Apply(WidgetStatus.Isolated, "new");
        Assert.Same(snapshot, snapshot.ApplyHideResult(result));
        snapshot.Apps[1] = snapshot.Apps[1].Apply(WidgetStatus.AndroidManaged, null);
        Assert.Same(snapshot, snapshot.ApplyHideResult(result));
    }

    [Fact]
    public void Isolated_filter_keeps_frozen_and_unconfirmed_hides_and_excludes_android()
    {
        var settings = WidgetSettings.Default with { Content = WidgetContent.Isolated };
        var snapshot = Catalog();
        Assert.Equal(["b", "c", "d", "e"], snapshot.Select(WidgetKind.Apps, settings).Select(a => a.PackageName));
        snapshot.Apps[1] = snapshot.Apps[1].Apply(WidgetStatus.Frozen, "active");
        Assert.Equal(["b", "c", "d", "e"], snapshot.Select(WidgetKind.Apps, settings).Select(a => a.PackageName));
    }

    [Fact]
    public void Widget_order_and_auto_add_are_independent_and_never_mutate_the_catalog()
    {
        var snapshot = Catalog();
        var manual = WidgetSettings.Default with { Order = WidgetOrder.Manual, Packages = ["c", "x", "a", "c"] };
        Assert.Equal(["c", "a", "b", "d", "e"], Names(manual));
        Assert.Equal(["c", "a"], Names(manual with { AutoAdd = false }));
        Assert.Equal(["c", "a"], Names(manual with { Content = WidgetContent.Selected }));
        Assert.Equal(["a", "c"], Names(manual with { Order = WidgetOrder.Alphabetical, AutoAdd = false }));
        Assert.Empty(Names(WidgetSettings.Default with { AutoAdd = false }));
        Assert.Equal(["a", "b", "c", "d", "e"], Names(WidgetSettings.Default));
        string[] Names(WidgetSettings settings) => snapshot.Select(WidgetKind.Apps, settings).Select(a => a.PackageName).ToArray();
    }

    [Fact]
    public void Single_widget_never_falls_back_to_another_application()
    {
        var snapshot = Catalog();
        Assert.Empty(snapshot.Select(WidgetKind.Single, WidgetSettings.Default));
        Assert.Empty(snapshot.Select(WidgetKind.Single, WidgetSettings.Default with { Packages = ["removed"] }));
        Assert.Empty(snapshot.Select(WidgetKind.Single, WidgetSettings.Default with { Packages = ["a", "b"] }));
        Assert.Equal("b", Assert.Single(snapshot.Select(WidgetKind.Single,
            WidgetSettings.Default with { Packages = ["b"] })).PackageName);
        Assert.Empty(snapshot.Select(WidgetKind.FreezeAll, WidgetSettings.Default));
    }

    [Theory]
    [InlineData(true, true, true, (int)WidgetStatus.Frozen)]
    [InlineData(false, true, true, (int)WidgetStatus.HideFailed)]
    [InlineData(false, true, false, (int)WidgetStatus.Pending)]
    [InlineData(false, false, false, (int)WidgetStatus.Isolated)]
    public void Catalog_only_shows_a_snowflake_after_confirmed_hide(bool hidden, bool pending, bool failed, int expected)
    {
        var package = new WidgetPackageInfo("work", "Work", 37, hidden, true, pending, failed, "session");
        var app = Assert.Single(WidgetApp.FromPackages([package]));
        Assert.Equal((WidgetStatus)expected, app.Status);
        Assert.Equal(hidden ? null : "session", app.LaunchId);
        Assert.Equal(37, app.VersionCode);
        Assert.Same(app, app.Apply(WidgetStatus.HideFailed, "stale"));
    }

    [Fact]
    public void Freeze_outcomes_are_per_package_and_ignore_a_newer_launch_or_manually_visible_app()
    {
        var active = Catalog().Apps[1];
        var hidden = new WidgetFreezeOutcome("b", "active", true);
        Assert.Equal(WidgetStatus.Frozen, active.ApplyFreezeOutcome(hidden).Status);
        Assert.Equal(WidgetStatus.HideFailed, active.ApplyFreezeOutcome(hidden with { Hidden = false }).Status);
        Assert.Same(active, active.ApplyFreezeOutcome(hidden with { PackageName = "a" }));
        Assert.Same(active, active.ApplyFreezeOutcome(hidden with { LaunchId = "previous" }));
        Assert.Equal(WidgetStatus.AndroidManaged,
            active.Apply(WidgetStatus.AndroidManaged, null).ApplyFreezeOutcome(hidden).Status);
    }

    [Fact]
    public void Partial_freeze_updates_only_matching_sessions_in_the_original_profile()
    {
        var snapshot = Catalog();
        var update = new WidgetFreezeUpdate(212,
        [
            new("b", "active", true),
            new("d", "pending", false),
            new("a", null, true)
        ]);

        Assert.False(snapshot.ApplyFreezeUpdate(update with { ProfileSerial = 213 }));
        Assert.Equal(WidgetStatus.Isolated, snapshot.Apps[1].Status);
        Assert.True(snapshot.ApplyFreezeUpdate(update));
        Assert.Equal(WidgetStatus.Frozen, snapshot.Apps[1].Status);
        Assert.Equal(WidgetStatus.HideFailed, snapshot.Apps[3].Status);
        Assert.Equal(WidgetStatus.AndroidManaged, snapshot.Apps[0].Status);
        Assert.False(snapshot.ApplyFreezeUpdate(update));
    }

    [Fact]
    public void Confirmed_package_state_supersedes_cache_even_when_launch_id_changed()
    {
        var frozen = Catalog().Apps[2];
        var closing = frozen.Confirm(false, true, true, false, "first");
        var failed = closing.Confirm(false, true, true, true, "second");
        Assert.Equal(WidgetStatus.Pending, closing.Status);
        Assert.Equal(WidgetStatus.HideFailed, failed.Status);
        Assert.Equal("second", failed.LaunchId);
        Assert.Same(failed, failed.Apply(WidgetStatus.Frozen, "first"));
        Assert.Null(failed.Confirm(true, true, true, true, "second").LaunchId);
        Assert.Null(failed.Confirm(false, false, false, false, "second").LaunchId);
    }

    [Fact]
    public void Missing_app_is_removed_only_on_confirmation_and_cannot_silently_change_a_single_widget()
    {
        var snapshot = Catalog() with { Complete = true };
        var missing = new PackageStateSnapshot(OperationResult.Success("ok"), false, false, null, false);
        Assert.Same(snapshot, snapshot.RemoveMissing("b", missing with { Result = OperationResult.Failure("offline") }));
        Assert.Same(snapshot, snapshot.RemoveMissing("b", missing with { Hidden = true }));
        Assert.Same(snapshot, snapshot.RemoveMissing("b", missing with { Installed = true }));

        var partial = snapshot.RemoveMissing("b", missing);
        Assert.False(partial.Complete);
        Assert.Null(partial.Find(212, "b"));
        Assert.NotNull(snapshot.Find(212, "b"));
        Assert.Empty(partial.Select(WidgetKind.Single, WidgetSettings.Default with { Packages = ["b"] }));
        Assert.True(partial.CanSavePackages(["a", "b"], ["b"]));
        Assert.False(partial.CanSavePackages(["a", "unseen"], ["b"]));
        Assert.False((partial with { Complete = true }).CanSavePackages(["a", "b"], ["b"]));
    }

    [Fact]
    public void Failed_launch_needs_signed_state_to_replace_a_snowflake_without_a_launch_ack()
    {
        var frozen = Catalog().Apps[2];
        Assert.Same(frozen, frozen.Apply(WidgetStatus.HideFailed, "missing-ack"));
        var state = new PackageStateSnapshot(OperationResult.Success("ok"), true, false,
            "missing-ack", false, true, true, true);
        Assert.Same(frozen, frozen.Confirm(state with { Result = OperationResult.Failure("offline") }));
        Assert.Same(frozen, frozen.Confirm(state with { Installed = false }));
        Assert.Same(frozen, frozen.Confirm(state with { AwaitingHide = null }));

        var failed = frozen.Confirm(state);
        Assert.Equal(WidgetStatus.HideFailed, failed.Status);
        Assert.Equal("missing-ack", failed.LaunchId);
        Assert.Same(failed, failed.Apply(WidgetStatus.Frozen, "previous"));
        Assert.Equal(WidgetStatus.Frozen, failed.Apply(WidgetStatus.Frozen, "missing-ack").Status);
    }

    [Fact]
    public void Actions_share_a_gate_and_debounce_only_the_same_target()
    {
        var gate = new WidgetActionGate();
        var snapshot = Catalog();
        Assert.True(gate.TryStart("c", 0));
        Assert.True(gate.IsPending(snapshot.Apps[2]));
        Assert.False(gate.TryStart("b", 800));
        Assert.False(gate.TryStart(null, 801));
        gate.Complete();
        Assert.True(gate.TryStart(null, 802));
        Assert.True(gate.Freezing);
        Assert.True(gate.IsPending(snapshot.Apps[1]));
        Assert.False(gate.IsPending(snapshot.Apps[0]));
        Assert.False(gate.IsPending(snapshot.Apps[2]));
        gate.Complete();
        Assert.False(gate.TryStart(null, 850));
        Assert.True(gate.TryStart("a", 851));
        gate.Complete();
        Assert.False(gate.TryStart("a", 1000));
        Assert.True(gate.TryStart("a", 1601));
    }

    [Theory]
    [InlineData(true, true, (int)WidgetStatus.Frozen)]
    [InlineData(true, false, (int)WidgetStatus.Frozen)]
    [InlineData(false, true, (int)WidgetStatus.Isolated)]
    [InlineData(false, false, (int)WidgetStatus.AndroidManaged)]
    public void Inventory_maps_visibility_and_isolation_to_status(
        bool hidden, bool isolationEnabled, int expected)
    {
        var app = Assert.Single(WidgetApp.FromInventory([
            App("example.app", "Example", hidden: hidden, isolationEnabled: isolationEnabled)
        ]));

        Assert.Equal((WidgetStatus)expected, app.Status);
    }

    [Fact]
    public void Activity_inventory_carries_the_version_for_a_newly_copied_app()
    {
        var app = Assert.Single(WidgetApp.FromInventory(
            [App("example", "Example", hidden: true, version: 17)]));
        Assert.Equal(17, app.VersionCode);
        Assert.Equal(WidgetStatus.Frozen, app.Status);
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(0, 1)]
    public void Activity_inventory_invalidates_old_icons_only_for_known_versions(long reported, long expected)
    {
        var previous = new WidgetSnapshot(10, [new WidgetApp("example", "Old", WidgetStatus.Frozen, VersionCode: 1)]);
        var app = Assert.Single(WidgetApp.FromInventory(
            [App("example", "New", hidden: true, version: reported)], previous));
        Assert.Equal(expected, app.VersionCode);
    }

    [Theory]
    [InlineData(2, 1L, false)]
    [InlineData(2, null, false)]
    [InlineData(2, 2L, true)]
    [InlineData(0, null, true)]
    public void Activity_icon_must_match_the_current_package_and_version(long current, long? received, bool accept)
    {
        var app = new WidgetApp("example", "Example", WidgetStatus.Frozen, VersionCode: current);
        byte[] png = [1, 2, 3];
        var response = new QueryAppIconsResponse(
            new Dictionary<string, byte[]?> { ["example"] = png },
            received.HasValue ? new Dictionary<string, long> { ["example"] = received.Value } : null);

        Assert.Same(accept ? png : null, app.MatchingActivityIcon(response));
        Assert.Null((app with { PackageName = "other" }).MatchingActivityIcon(response));
    }

    [Fact]
    public void Icon_fallback_only_requests_missing_images_with_a_known_version()
    {
        WidgetApp[] apps = [
            new("loaded", "A", WidgetStatus.Frozen, VersionCode: 1),
            new("absent", "B", WidgetStatus.Frozen, VersionCode: 2),
            new("null", "C", WidgetStatus.Isolated, VersionCode: 3),
            new("empty", "D", WidgetStatus.AndroidManaged, VersionCode: 4),
            new("unknown", "E", WidgetStatus.Frozen)
        ];
        var icons = new Dictionary<string, byte[]?> { ["loaded"] = [1], ["null"] = null, ["empty"] = [] };

        Assert.Equal(apps[1..4], WidgetApp.MissingVersionedIcons(apps, icons));
        icons.Clear();
        Assert.Equal(apps[..4], WidgetApp.MissingVersionedIcons(apps, icons));
    }

    [Fact]
    public void Widget_icons_are_requested_for_the_versions_in_the_rendered_snapshot()
    {
        var request = WidgetApp.IconRequest([
            new("org.first", "First", WidgetStatus.Frozen, VersionCode: 14),
            new("org.second", "Second", WidgetStatus.AndroidManaged, VersionCode: 4_294_967_301)
        ]);
        Assert.True(request.WidgetSize);
        Assert.Equal(["org.first", "org.second"], request.PackageNames);
        Assert.Equal(14, request.ExpectedVersions!["org.first"]);
        Assert.Equal(4_294_967_301, request.ExpectedVersions["org.second"]);
    }

    [Fact]
    public void Inventory_filters_system_nonlaunchable_uninstalled_and_unnamed_packages()
    {
        var result = WidgetApp.FromInventory([
            App("system", "System", system: true),
            App("background", "Background", canLaunch: false),
            App("removed", "Removed", installed: false),
            App("  ", "Invalid"),
            App("hidden", "Hidden", installed: false, hidden: true),
            App("visible", "Visible")
        ]);

        Assert.Equal(["hidden", "visible"], result.Select(app => app.PackageName));
    }

    [Fact]
    public void Inventory_deduplicates_and_orders_by_label_then_package()
    {
        var result = WidgetApp.FromInventory([
            App("z.package", "Alpha"),
            App("b.package", "Beta"),
            App("a.package", "Alpha"),
            App("z.package", "Duplicate"),
            App("zzz.fallback", " ")
        ]);

        Assert.Equal(["a.package", "z.package", "b.package", "zzz.fallback"],
            result.Select(app => app.PackageName));
        Assert.Equal("zzz.fallback", result[^1].Label);
    }

    [Fact]
    public void Repeated_freeze_callback_cannot_overwrite_a_newer_session_after_refresh()
    {
        var app = new WidgetApp("example", "Example", WidgetStatus.Frozen)
            .Apply(WidgetStatus.Isolated, "first")
            .Apply(WidgetStatus.Isolated, "second");
        var refreshed = Assert.Single(WidgetApp.FromInventory(
            [App("example", "Example", isolationEnabled: true)], new WidgetSnapshot(42, [app])));

        Assert.Equal(WidgetStatus.Isolated, refreshed.Apply(WidgetStatus.Frozen, "first").Status);
        Assert.Equal(WidgetStatus.Frozen, refreshed.Apply(WidgetStatus.Frozen, "second").Status);
        Assert.Equal(WidgetStatus.Frozen, refreshed.Apply(WidgetStatus.Frozen, null).Status);
        Assert.Equal(WidgetStatus.AndroidManaged, refreshed.Apply(WidgetStatus.AndroidManaged, null)
            .Apply(WidgetStatus.Frozen, "second").Status);
    }

    [Fact]
    public void Snapshot_requires_matching_profile_serial_and_exact_package()
    {
        var app = new WidgetApp("example.app", "Example", WidgetStatus.Frozen);
        var snapshot = new WidgetSnapshot(10, [app]);

        Assert.Same(app, snapshot.Find(10, "example.app"));
        Assert.Null(snapshot.Find(11, "example.app"));
        Assert.Null(snapshot.Find(-1, "example.app"));
        Assert.Null(snapshot.Find(10, "Example.App"));
        Assert.Null(snapshot.Find(10, "other.app"));
        Assert.Null(new WidgetSnapshot(-1, [app]).Find(-1, "example.app"));
    }

    [Theory]
    [InlineData(0, 0, 2, 2)]
    [InlineData(195, 140, 3, 6)]
    [InlineData(224, 131, 3, 3)]
    [InlineData(203, 218, 3, 6)]
    [InlineData(224, 139, 3, 3)]
    [InlineData(164, 71, 2, 2)]
    [InlineData(257, 71, 3, 3)]
    [InlineData(350, 174, 4, 8)]
    [InlineData(350, 379, 4, 16)]
    [InlineData(396, 356, 5, 20)]
    [InlineData(1000, 1000, 6, 30)]
    public void Grid_clamps_dimensions_and_uses_available_cells(
        int width, int height, int columns, int capacity)
    {
        var grid = WidgetGrid.Fit(width, height, 100, 0);

        Assert.Equal(columns, grid.Columns);
        Assert.Equal(capacity - 1, grid.Count);
        Assert.Equal(0, grid.Start);
        Assert.Equal(capacity - 1, grid.NextStart);
    }

    [Theory]
    [InlineData(195, 140, 17)]
    [InlineData(224, 131, 43)]
    [InlineData(0, 0, 7)]
    [InlineData(396, 356, 67)]
    public void Pages_cover_every_app_once_and_cycle_back_to_start(int width, int height, int total)
    {
        var seen = new List<int>();
        var start = 0;
        var size = new WidgetSize(width, height);
        do
        {
            var grid = WidgetGrid.Fit(width, height, total, start);
            Assert.Equal(size.Columns * size.Rows - 1, grid.NextCell);
            Assert.InRange(grid.Count, 1, grid.NextCell);
            seen.AddRange(Enumerable.Range(grid.Start, grid.Count));
            start = grid.NextStart;
            Assert.True(seen.Count <= total);
        } while (start != 0);

        Assert.Equal(Enumerable.Range(0, total), seen);
    }

    [Fact]
    public void Rotating_a_tablet_keeps_the_first_app_and_pages_forward_from_the_visible_grid()
    {
        var landscape = WidgetGrid.Fit(488, 104, 11, 0);
        var second = WidgetGrid.Fit(488, 104, 11, landscape.NextStart);
        var portrait = WidgetGrid.Fit(338, 120, 11, landscape.NextStart);
        var final = WidgetGrid.Fit(338, 120, 11, portrait.NextStart);

        Assert.Equal(5, second.Start);
        Assert.Equal(second.Start, portrait.Start);
        Assert.Equal(3, portrait.Count);
        Assert.Equal(8, final.Start);
        Assert.Equal(0, final.NextStart);
        Assert.Equal(0, WidgetGrid.Fit(488, 104, 11, final.Start).NextStart);
    }

    [Fact]
    public void Resize_recalculates_pages_and_resets_an_out_of_range_page()
    {
        var large = WidgetGrid.Fit(396, 356, 12, 0);
        var small = WidgetGrid.Fit(0, 0, 12, 5);
        var expanded = WidgetGrid.Fit(396, 356, 12, 5);

        Assert.Equal(new WidgetGrid(5, 0, 12, -1), large);
        Assert.Equal(new WidgetGrid(2, 5, 1, 6, 1), small);
        Assert.Equal(large, expanded);
        Assert.Equal(new WidgetGrid(2, 0, 1, 1, 1), WidgetGrid.Fit(0, 0, 12, 99));
        Assert.Equal(new WidgetGrid(2, 0, 1, 1, 1), WidgetGrid.Fit(0, 0, 12, -1));
    }

    [Fact]
    public void Empty_inventory_has_no_pages()
    {
        Assert.Empty(WidgetApp.FromInventory([]));
        Assert.Null(new WidgetSnapshot(10, []).Find(10, "example.app"));
        Assert.Equal(new WidgetGrid(1, 0, 0, -1), WidgetGrid.Fit(200, 140, 0, 9));
    }

    [Fact]
    public void Page_comparison_ignores_off_page_changes_and_launch_metadata()
    {
        var size = new WidgetSize(224, 131);
        var before = Catalog().Apps;
        var after = before.ToArray();
        after[0] = after[0] with { LaunchId = "new-launch" };
        after[2] = after[2] with { Status = WidgetStatus.Isolated, VersionCode = 8 };

        Assert.False(WidgetGrid.PageChanged(size, 0, before, after));
        Assert.True(WidgetGrid.PageChanged(size, 2, before, after));
    }

    [Theory]
    [InlineData("status")]
    [InlineData("version")]
    [InlineData("label")]
    [InlineData("package")]
    public void Page_comparison_detects_visible_cell_changes(string change)
    {
        var before = Catalog().Apps;
        var after = before.ToArray();
        after[1] = change switch
        {
            "status" => after[1] with { Status = WidgetStatus.Frozen },
            "version" => after[1] with { VersionCode = 13 },
            "label" => after[1] with { Label = "New label" },
            _ => after[1] with { PackageName = "other" }
        };

        Assert.True(WidgetGrid.PageChanged(new(224, 131), 0, before, after));
    }

    [Fact]
    public void Page_comparison_detects_paging_action_and_geometry_changes()
    {
        var size = new WidgetSize(224, 131);
        var before = Catalog().Apps;

        // The same two visible cells now lead back to the first page.
        Assert.True(WidgetGrid.PageChanged(size, 2, before, before[..4]));
        // The grid collapses to a single page, resetting the start and removing Next.
        Assert.True(WidgetGrid.PageChanged(size, 2, before, before[..3]));
        // An appended item does not change the first page or its Next action.
        Assert.False(WidgetGrid.PageChanged(size, 0, before, [.. before, new("f", "Foxtrot", WidgetStatus.Frozen)]));
        // Reordering visible apps changes their click targets.
        Assert.True(WidgetGrid.PageChanged(size, 0, before, [before[1], before[0], .. before[2..]]));
    }

    [Fact]
    public void Page_comparison_handles_empty_and_out_of_range_pages()
    {
        var size = new WidgetSize(224, 131);
        var apps = Catalog().Apps;
        Assert.False(WidgetGrid.PageChanged(size, 9, [], []));
        Assert.True(WidgetGrid.PageChanged(size, 9, [], [apps[0]]));
        Assert.False(WidgetGrid.PageChanged(size, 9, apps, apps.ToArray()));
        Assert.True(WidgetGrid.PageChanged(size, 4, apps, apps[..4]));
    }

    private static AppServiceModel App(
        string package, string label, bool hidden = false, bool isolationEnabled = false,
        bool system = false, bool canLaunch = true, bool installed = true, long version = 0) => new()
    {
        PackageName = package,
        Label = label,
        VersionCode = version,
        IsHidden = hidden,
        IsIsolationEnabled = isolationEnabled,
        IsSystem = system,
        CanLaunch = canLaunch,
        IsInstalled = installed
    };
}
