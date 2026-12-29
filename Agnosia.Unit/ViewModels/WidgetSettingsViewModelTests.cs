using Agnosia.Models;
using Agnosia.Platform;
using Agnosia.Unit.TestDoubles;
using Agnosia.Unit.TestSupport;
using Agnosia.ViewModels;
using Xunit;

namespace Agnosia.Unit.ViewModels;

public sealed class WidgetSettingsViewModelTests
{
    private static readonly WidgetAppChoice[] Apps =
    [
        new("a", "Alpha", true),
        new("b", "Beta", false),
        new("c", "Gamma", true)
    ];

    [Fact]
    public void Single_widget_keeps_exactly_one_selection()
    {
        var editor = new WidgetSettingsViewModel(WidgetKind.Single,
            WidgetSettings.Default with { Packages = ["a"] }, Apps);
        editor.Apps.Single(a => a.PackageName == "b").IsSelected = true;
        Assert.True(editor.IsValid);
        Assert.Equal(["b"], editor.Capture().Packages);
        Assert.False(editor.AutoAdd);
        editor.Apps.Single(a => a.PackageName == "b").IsSelected = false;
        Assert.False(editor.IsValid);
    }

    [Fact]
    public void Manual_order_and_selection_are_saved_and_survive_refresh()
    {
        var editor = new WidgetSettingsViewModel(WidgetKind.Apps,
            WidgetSettings.Default with
            {
                Content = WidgetContent.Selected, Order = WidgetOrder.Manual,
                AutoAdd = false, Packages = ["c", "a"]
            }, Apps);
        editor.MoveDownCommand.Execute(editor.Apps[0]);
        editor.Apps.Single(a => a.PackageName == "b").IsSelected = true;
        var draft = editor.Capture();
        Assert.Equal(["a", "c", "b"], draft.Packages);

        editor.UpdateChoices([.. Apps, new("d", "Delta", false)], draft.Packages);
        Assert.Equal(["a", "c", "b"], editor.Capture().Packages);
        Assert.False(editor.Apps.Single(a => a.PackageName == "d").IsSelected);
    }

    [Fact]
    public void Selected_content_disables_auto_add_and_background_keeps_transparency_in_range()
    {
        var editor = new WidgetSettingsViewModel(WidgetKind.Apps, WidgetSettings.Default, Apps);
        editor.ContentIndex = (int)WidgetContent.Selected;
        editor.Transparency = 120;
        Assert.False(editor.AutoAdd);
        Assert.False(editor.Capture().AutoAdd);
        Assert.Equal(100, editor.Capture().Transparency);
        Assert.All(editor.Apps, app => Assert.True(app.CanSelect));
    }

    [Fact]
    public void Disabled_auto_add_does_not_include_new_apps_until_selected()
    {
        var editor = new WidgetSettingsViewModel(WidgetKind.Apps,
            WidgetSettings.Default with { AutoAdd = false, Packages = ["a"] }, Apps);
        Assert.Equal(["a"], editor.Capture().Packages);
        editor.UpdateChoices([.. Apps, new("d", "Delta", false)], editor.Capture().Packages);
        Assert.Equal(["a"], editor.Capture().Packages);
        editor.Apps.Single(a => a.PackageName == "d").IsSelected = true;
        Assert.Equal(["a", "d"], editor.Capture().Packages);
    }

    [Fact]
    public void Isolated_filter_keeps_saved_packages_when_status_changes()
    {
        var editor = new WidgetSettingsViewModel(WidgetKind.Apps,
            WidgetSettings.Default with
            {
                Content = WidgetContent.Isolated, Order = WidgetOrder.Manual,
                AutoAdd = false, Packages = ["a", "c"]
            }, Apps);
        editor.UpdateChoices([new("a", "Alpha", false), new("b", "Beta", true), new("c", "Gamma", true)],
            editor.Capture().Packages);
        Assert.False(editor.Apps.Single(a => a.PackageName == "a").IsVisibleInList);
        Assert.True(editor.Apps.Single(a => a.PackageName == "b").IsVisibleInList);
        Assert.Equal(["a", "c"], editor.Capture().Packages);
        editor.MoveUpCommand.Execute(editor.Apps.Single(a => a.PackageName == "c"));
        Assert.Equal(["a", "c"], editor.Capture().Packages);
    }

    [Fact]
    public void Only_a_complete_inventory_can_remove_missing_packages_from_a_manual_draft()
    {
        var editor = new WidgetSettingsViewModel(WidgetKind.Apps, WidgetSettings.Default with
        {
            AutoAdd = false, Content = WidgetContent.Selected, Order = WidgetOrder.Manual, Packages = ["c", "a"]
        }, Apps);
        editor.UpdateChoices([Apps[0]], editor.Capture().Packages);
        Assert.Equal(["c", "a"], editor.Capture().Packages);
        editor.UpdateChoices([Apps[0]], editor.Capture().Packages, catalogComplete: true);
        Assert.Equal(["a"], editor.Capture().Packages);
        Assert.Single(editor.Apps);

        var single = new WidgetSettingsViewModel(WidgetKind.Single, WidgetSettings.Default with { Packages = ["c"] }, Apps);
        single.UpdateChoices([Apps[0]], single.Capture().Packages, catalogComplete: true);
        Assert.False(single.IsValid);
        Assert.Empty(single.Capture().Packages);
    }

    [Fact]
    public void A_search_only_filters_display_and_clears_when_the_list_becomes_short()
    {
        var many = Enumerable.Range(1, 11).Select(i => new WidgetAppChoice($"pkg.{i}", $"App {i}", true));
        var editor = new WidgetSettingsViewModel(WidgetKind.Apps, WidgetSettings.Default with
        {
            AutoAdd = false, Content = WidgetContent.Selected, Order = WidgetOrder.Manual, Packages = ["pkg.9", "pkg.3"]
        }, many);
        Assert.True(editor.ShowSearch);
        editor.Search = " PKG.3 ";
        Assert.Equal("pkg.3", Assert.Single(editor.Apps, app => app.IsVisibleInList).PackageName);
        Assert.All(editor.Apps, app => Assert.False(app.CanMove));
        Assert.Equal(["pkg.9", "pkg.3"], editor.Capture().Packages);
        editor.Search = "no matches";
        Assert.True(editor.NoMatchingApps);
        editor.UpdateChoices(many.Take(4), editor.Capture().Packages, catalogComplete: true);
        Assert.False(editor.ShowSearch);
        Assert.Empty(editor.Search);
        Assert.False(editor.NoMatchingApps);
        Assert.Equal(["pkg.3"], editor.Capture().Packages);
    }

    [Fact]
    public async Task A_newly_pinned_widget_opens_its_own_draft_and_profile_changes_discard_old_drafts()
    {
        var first = new WidgetInstance(8, WidgetKind.Apps, "Apps", WidgetSettings.Default);
        var service = new WidgetTestService { Snapshot = new([first], Apps, true, true, 212, true) };
        var workspace = CreateWorkspace(service);
        await workspace.OpenWidgetSettingsAsync(null);
        Assert.NotNull(workspace.WidgetEditor);
        workspace.WidgetEditor.ShowLabels = false;
        await workspace.RequestWidgetCommand.ExecuteAsync(WidgetKind.Single);
        service.Snapshot = service.Snapshot with
        {
            Widgets = [first, new(9, WidgetKind.Single, "Single", WidgetSettings.Default with { Packages = ["a"] })]
        };
        await workspace.RefreshWidgetSettingsCommand.ExecuteAsync(null);
        Assert.Equal(9, workspace.SelectedWidget?.Id);
        Assert.True(workspace.WidgetEditor!.IsSingle);
        Assert.Equal(["a"], workspace.WidgetEditor.Capture().Packages);

        workspace.SelectedWidget = workspace.WidgetInstances[0];
        Assert.False(workspace.WidgetEditor!.ShowLabels);
        service.Snapshot = service.Snapshot with { ProfileSerial = 308, Widgets = [first] };
        await workspace.RefreshWidgetSettingsCommand.ExecuteAsync(null);
        Assert.True(workspace.WidgetEditor!.ShowLabels);
        Assert.Empty(service.Saved);
    }

    [Fact]
    public async Task Editor_loads_only_on_open_and_resume_preserves_unsaved_changes()
    {
        var service = new WidgetTestService
        {
            Snapshot = new WidgetEditorSnapshot(
                [new(1, WidgetKind.Apps, "Apps", WidgetSettings.Default)], Apps, true, true)
        };
        var workspace = CreateWorkspace(service);
        Assert.Equal(0, service.LoadCount);
        await workspace.OpenWidgetSettingsAsync(null);
        Assert.Equal(1, service.LoadCount);
        Assert.True(workspace.IsWidgetSettingsOpen);
        Assert.NotNull(workspace.WidgetEditor);
        workspace.WidgetEditor.ShowLabels = false;
        workspace.ResumeWidgetSettings();
        Assert.Equal(2, service.LoadCount);
        Assert.False(workspace.WidgetEditor.ShowLabels);
        Assert.Empty(service.Saved);
        await workspace.SaveWidgetSettingsCommand.ExecuteAsync(null);
        Assert.False(Assert.Single(service.Saved).ShowLabels);
        Assert.True(workspace.IsWidgetSettingsOpen);
    }

    [Fact]
    public async Task Closing_during_load_does_not_reopen_editor()
    {
        var pending = new TaskCompletionSource<WidgetEditorSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new WidgetTestService { Pending = pending.Task };
        var workspace = CreateWorkspace(service);
        var opening = workspace.OpenWidgetSettingsAsync(null);
        workspace.CloseWidgetSettings();
        pending.SetResult(new([new(1, WidgetKind.Apps, "Apps", WidgetSettings.Default)], Apps, true, true));
        await opening;
        Assert.False(workspace.IsWidgetSettingsOpen);
        Assert.Empty(workspace.WidgetInstances);
        Assert.Null(workspace.WidgetEditor);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Failed_freeze_opens_the_work_card_until_frozen_or_isolation_disabled(bool alreadyListed, bool retrySucceeded)
    {
        var app = TestSnapshots.App(ProfileKind.Work, isHidden: true) with { IsIsolationEnabled = true };
        var platform = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new([TestSnapshots.App(ProfileKind.Personal)], alreadyListed ? [app] : [])
        };
        var service = new WidgetTestService();
        var workspace = TestWorkspaceFactory.Create(platform, settings: service);
        await workspace.EnsureInitializedAsync();
        await AsyncAssert.EventuallyAsync(() => workspace.VisibleApps.Count == 1, "Initial inventory should load.");
        platform.AppInventory = new([], [app with { IsHidden = false }]);
        service.Navigation = new(5, app.PackageName);
        workspace.HandlePrimaryActivityResumed();
        await AsyncAssert.EventuallyAsync(() => workspace.SelectedApp is { IsHidden: false }, "The failed work app should open.");
        var selected = Assert.IsType<AppItemViewModel>(workspace.SelectedApp);
        Assert.Equal(ProfileKind.Work, selected.Snapshot.Profile);
        Assert.True(workspace.IsAppControlWindowOpen);
        Assert.Equal("WidgetFreezeFailed", selected.OperationFeedback);
        platform.AppInventory = new([], [app with { IsHidden = retrySucceeded, IsIsolationEnabled = retrySucceeded }]);
        if (retrySucceeded) workspace.HandleWorkAppFrozen(app.PackageName);
        else await workspace.RefreshCommand.ExecuteAsync(null);
        await AsyncAssert.EventuallyAsync(() => !selected.HasOperationFeedback, "Resolved failures should clear the warning.");
        Assert.Equal(retrySucceeded, selected.IsHidden);
        Assert.Equal(retrySucceeded, selected.IsAgnosiaManaged);
        Assert.Same(selected, workspace.SelectedApp);
    }

    private static DashboardWorkspaceViewModel CreateWorkspace(WidgetTestService settings) =>
        TestWorkspaceFactory.Create(settings: settings);

    private sealed class WidgetTestService : ISettingsPlatformService, IWidgetPlatformService
    {
        public WidgetEditorSnapshot Snapshot { get; set; } = new([], [], false, false);
        public Task<WidgetEditorSnapshot>? Pending { get; init; }
        public int LoadCount { get; private set; }
        public List<WidgetSettings> Saved { get; } = [];

        public WidgetNavigation? Navigation { get; set; }

        public WidgetNavigation? TakeWidgetNavigation()
        {
            var request = Navigation;
            Navigation = null;
            return request;
        }

        public Task<WidgetEditorSnapshot> LoadWidgetEditorAsync(CancellationToken cancellationToken = default)
        {
            LoadCount++;
            return Pending ?? Task.FromResult(Snapshot);
        }

        public Task<OperationResult> SaveWidgetSettingsAsync(int widgetId, long profileSerial, WidgetSettings settings,
            CancellationToken cancellationToken = default)
        {
            Saved.Add(settings);
            return Task.FromResult(OperationResult.Success("Saved"));
        }

        public Task<OperationResult> RequestWidgetAsync(WidgetKind kind, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult.Success("Requested"));
        public void SetCommandTransportPreference(CommandTransportPreference preference) { }
        public Task<OperationResult> SaveSettingsAsync(AppSettingsSnapshot settings, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult.Success("Saved"));
        public Task<OperationResult> OpenDocumentsUiAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult.Success("Opened"));
    }
}
