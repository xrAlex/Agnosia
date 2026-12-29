using Agnosia.Models;
using Agnosia.Unit.TestDoubles;
using Agnosia.Unit.TestSupport;
using Xunit;

namespace Agnosia.Unit.ViewModels;

public sealed class DashboardWorkspaceSnapshotTests
{
    [Fact]
    public async Task Overview_counts_installed_and_hidden_user_apps_without_a_complete_code_check()
    {
        var checkedApp = TestSnapshots.App(ProfileKind.Personal, "test.checked") with
        {
            PrivacyReport = new() { CodeState = ApkCheckState.Checked }
        };
        var partial = TestSnapshots.App(ProfileKind.Personal, "test.partial") with
        {
            PrivacyReport = new() { CodeState = ApkCheckState.Partial }
        };
        var pending = TestSnapshots.App(ProfileKind.Work, "test.pending");
        var limited = TestSnapshots.App(ProfileKind.Work, "test.limited") with
        {
            PrivacyReport = new() { CodeState = ApkCheckState.LimitReached,
                Coverage = new() { DexFiles = 1, DexRead = 0, Gaps = ApkCoverageGap.CodeLimit, NativeFiles = 3 } }
        };
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new DashboardAppInventorySnapshot(
                [checkedApp, partial, TestSnapshots.App(ProfileKind.Personal, "test.system", isSystem: true)],
                [pending, limited, TestSnapshots.App(ProfileKind.Work, "test.hidden", isInstalled: false, isHidden: true),
                TestSnapshots.App(ProfileKind.Work, "test.removed", isInstalled: false)])
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        await AsyncAssert.EventuallyAsync(() => owner.HasCurrentOverviewInventory, "Inventory should load.");
        Assert.Equal("Основной код проверен у 1 из 5\nЧастично — 1\nНедоступен — 1\nС библиотеками — 1",
            owner.RiskCodeCoverageText);

        var changes = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        owner.PropertyChanged += (_, args) => changes.Enqueue(args.PropertyName);
        services.AppInventory = new DashboardAppInventorySnapshot(
            [checkedApp, partial with { PrivacyReport = new() { CodeState = ApkCheckState.Checked } }],
            [pending with { PrivacyReport = new() { CodeState = ApkCheckState.Checked } },
                limited with { PrivacyReport = new() { CodeState = ApkCheckState.Checked } }]);
        await owner.RefreshCommand.ExecuteAsync(null);
        await AsyncAssert.EventuallyAsync(() => owner.HasCurrentOverviewInventory &&
            owner.RiskCodeCoverageText == "Основной код проверен у 4 из 4", "Coverage should refresh.");
        Assert.Contains(nameof(owner.RiskCodeCoverageText), changes);
    }

    [Fact]
    public async Task Returning_to_apps_refreshes_lazy_icon_bindings_without_resetting_the_list()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new DashboardAppInventorySnapshot([TestSnapshots.App(ProfileKind.Personal)], [])
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        await AsyncAssert.EventuallyAsync(() => viewModel.VisibleApps.Count == 1, "Initial inventory should load.");
        viewModel.OpenAppsSectionCommand.Execute(null);
        var visibleApps = viewModel.VisibleApps;
        var card = Assert.Single(visibleApps);
        viewModel.OpenOverviewSectionCommand.Execute(null);
        var changed = new List<string?>();
        card.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        viewModel.OpenAppsSectionCommand.Execute(null);

        Assert.Same(visibleApps, viewModel.VisibleApps);
        Assert.Contains(nameof(card.Icon), changed);
        Assert.Contains(nameof(card.HasIcon), changed);
        Assert.Contains(nameof(card.ShowMonogram), changed);
        Assert.Empty(services.AppIconLoadRequests);
    }

    [Fact]
    public async Task Inventory_refresh_updates_cards_without_resetting_unchanged_visible_items()
    {
        var app = TestSnapshots.App(ProfileKind.Personal, "test.catalog", "Before");
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new DashboardAppInventorySnapshot([app], [])
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        await AsyncAssert.EventuallyAsync(() => viewModel.VisibleApps.Count == 1, "Initial inventory should load.");
        var visibleApps = viewModel.VisibleApps;
        var card = Assert.Single(visibleApps);
        var resetCount = 0;
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(viewModel.VisibleApps)) resetCount++;
        };
        services.AppInventory = new DashboardAppInventorySnapshot([app with { Label = "After" }], []);

        await viewModel.RefreshCommand.ExecuteAsync(null);
        await AsyncAssert.EventuallyAsync(() => card.Label == "After", "Card should receive the new snapshot.");

        Assert.Same(visibleApps, viewModel.VisibleApps);
        Assert.Equal(0, resetCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Inventory_started_before_a_freeze_cannot_restore_the_old_state(bool force)
    {
        var work = TestSnapshots.App(ProfileKind.Work) with { IsIsolationEnabled = force };
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new([], [work with { IsHidden = force }])
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        await AsyncAssert.EventuallyAsync(() => viewModel.HasCurrentOverviewInventory, "Initial inventory should load.");
        viewModel.SelectWorkCommand.Execute(null);
        var card = Assert.Single(viewModel.VisibleApps);
        var pending = new TaskCompletionSource<DashboardAppInventorySnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken staleRead = default;
        services.LoadAppInventoryHandler = (_, cancellation) =>
        {
            staleRead = cancellation;
            return pending.Task;
        };
        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.False(viewModel.HasCurrentOverviewInventory);

        services.LoadAppInventoryHandler = null;
        services.AppInventory = new([], [work with { IsHidden = true, IsIsolationEnabled = true, Label = "Updated" }]);
        if (force)
            await card.ForceFreezeCommand.ExecuteAsync(null);
        else
            await card.ToggleFrozenCommand.ExecuteAsync(null);
        Assert.True(card.IsHidden);
        Assert.True(staleRead.IsCancellationRequested);
        pending.SetResult(new([], [work]));
        await AsyncAssert.EventuallyAsync(() => viewModel.HasCurrentOverviewInventory, "Refresh should finish.");

        Assert.Same(card, Assert.Single(viewModel.VisibleApps));
        Assert.True(card.IsHidden);
        Assert.True(card.IsAgnosiaManaged);
        Assert.Equal("Updated", card.Label);
        Assert.Equal("Ok", viewModel.StatusMessage);
        Assert.False(viewModel.StatusIsError);
    }

    [Fact]
    public async Task Inventory_refresh_publishes_changed_order_and_removes_stale_cards()
    {
        var first = TestSnapshots.App(ProfileKind.Personal, "test.first", "First");
        var second = TestSnapshots.App(ProfileKind.Personal, "test.second", "Second");
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new DashboardAppInventorySnapshot([first, second], [])
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        await AsyncAssert.EventuallyAsync(() => viewModel.VisibleApps.Count == 2, "Initial inventory should load.");
        var firstCard = viewModel.VisibleApps[0];
        var secondCard = viewModel.VisibleApps[1];
        services.AppInventory = new DashboardAppInventorySnapshot([second, first], []);

        await viewModel.RefreshCommand.ExecuteAsync(null);
        await AsyncAssert.EventuallyAsync(() => ReferenceEquals(viewModel.VisibleApps[0], secondCard), "New order should appear.");
        Assert.Same(firstCard, viewModel.VisibleApps[1]);

        services.AppInventory = new DashboardAppInventorySnapshot([second], []);
        await viewModel.RefreshCommand.ExecuteAsync(null);
        await AsyncAssert.EventuallyAsync(() => viewModel.VisibleApps.Count == 1, "Removed card should disappear.");
        Assert.Same(secondCard, Assert.Single(viewModel.VisibleApps));
    }

    [Fact]
    public async Task Command_transport_selection_loads_and_switches_between_manual_and_auto()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(settings: AppSettingsSnapshot.Default with
            {
                CommandTransport = CommandTransportPreference.Activity
            })
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();

        Assert.True(viewModel.IsActivityTransportSelected);
        viewModel.SelectProviderTransportCommand.Execute(null);
        Assert.True(viewModel.IsProviderTransportSelected);
        Assert.Equal(CommandTransportPreference.Provider, services.SelectedTransportPreferences.Last());
        Assert.Empty(services.SavedSettings);
        viewModel.SelectAutoTransportCommand.Execute(null);
        Assert.True(viewModel.IsAutoTransportSelected);
        Assert.Equal(CommandTransportPreference.Auto, services.SelectedTransportPreferences.Last());
    }

    [Fact]
    public async Task RefreshDoesNotRestorePersistedTransportWhileSelectionIsPendingSave()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(settings: AppSettingsSnapshot.Default with
            {
                CommandTransport = CommandTransportPreference.Activity
            })
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();

        viewModel.SelectProviderTransportCommand.Execute(null);
        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsProviderTransportSelected);
        Assert.Equal(CommandTransportPreference.Provider, services.SelectedTransportPreferences.Last());
    }

    [Fact]
    public async Task A_refresh_preserves_unsaved_settings_and_picks_up_module_changes_in_the_same_snapshot()
    {
        var services = new TestPlatformServices { DashboardProfile = TestSnapshots.Dashboard() };
        // Keep the edits pending until the explicit refresh, even on a heavily loaded test runner.
        var viewModel = TestWorkspaceFactory.Create(services,
            delayAsync: static (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));
        await viewModel.EnsureInitializedAsync();
        viewModel.OpenSettingsSectionCommand.Execute(null);
        viewModel.ShowAllApps = true;
        viewModel.LoggingEnabled = false;
        viewModel.SelectLightThemeCommand.Execute(null);
        viewModel.TunguskaAutomationToken = "pending-edit";
        Assert.Empty(services.SavedSettings);
        services.DashboardProfile = TestSnapshots.Dashboard(settings: AppSettingsSnapshot.Default with
        {
            CrossProfileFileShuttleEnabled = true
        });

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.True(viewModel.ShowAllApps);
        Assert.False(viewModel.LoggingEnabled);
        Assert.True(viewModel.IsLightThemeSelected);
        Assert.True(viewModel.CrossProfileFileShuttleEnabled);
        Assert.Equal("pending-edit", viewModel.TunguskaAutomationToken);
        var saved = Assert.Single(services.SavedSettings);
        Assert.Equal(services.DashboardProfile.Settings with
        {
            ShowAllApps = true,
            LoggingEnabled = false,
            Theme = AppThemeKind.Light,
            TunguskaAutomationToken = "pending-edit"
        }, saved);
    }

    [Fact]
    public async Task Filter_save_at_the_end_of_a_refresh_starts_one_follow_up_inventory()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            LoadAppInventoryHandler = (profile, _) => Task.FromResult(profile.Settings.ShowAllApps
                ? new DashboardAppInventorySnapshot([TestSnapshots.App(ProfileKind.Personal)], [])
                : DashboardAppInventorySnapshot.Empty)
        };
        services.SaveSettingsHandler = (settings, _) =>
        {
            services.DashboardProfile = TestSnapshots.Dashboard(settings: settings);
            return Task.FromResult(OperationResult.Success("Ok"));
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.ShowAllApps = true;

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(3, services.AppInventoryLoadCount);
        Assert.Equal(1, viewModel.TotalManagedAppsCount);
        Assert.True(viewModel.HasCurrentOverviewInventory);
    }

    [Fact]
    public async Task Concurrent_dashboard_refreshes_share_the_same_generation()
    {
        var services = new TestPlatformServices { DashboardProfile = TestSnapshots.Dashboard() };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        services.LoadModulesHandler = async _ => { entered.TrySetResult(); await release.Task; return []; };
        var first = viewModel.RefreshCommand.ExecuteAsync(null);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var duplicate = viewModel.RefreshCommand.ExecuteAsync(null);
        release.SetResult();
        await Task.WhenAll(first, duplicate);
        Assert.Equal(2, services.DashboardProfileLoadCount);
    }

    [Fact]
    public async Task Refresh_reports_updated_only_after_inventory_is_loaded()
    {
        var inventory = new TaskCompletionSource<DashboardAppInventorySnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            LoadAppInventoryHandler = (_, cancellation) => inventory.Task.WaitAsync(cancellation)
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();

        Assert.Equal("LoadingApps", viewModel.StatusMessage);
        inventory.SetResult(new DashboardAppInventorySnapshot([], [
            TestSnapshots.App(ProfileKind.Work, "ru.fourpda.client", "4pda")
        ]));
        await AsyncAssert.EventuallyAsync(
            () => viewModel.WorkAppsCount == 1 && viewModel.StatusMessage == "Updated",
            "Refresh should report success only after the app inventory has been applied.");
        Assert.False(viewModel.StatusIsError);
    }

    [Fact]
    public async Task Overview_waits_for_inventory_and_notifies_when_even_an_empty_inventory_is_ready()
    {
        var inventory = new TaskCompletionSource<DashboardAppInventorySnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            LoadAppInventoryHandler = (_, cancellation) => inventory.Task.WaitAsync(cancellation)
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();

        Assert.False(viewModel.IsOperationActive);
        Assert.False(viewModel.HasCurrentOverviewInventory);
        Assert.Equal("Syncing", viewModel.OverviewHeadline);
        Assert.Equal("Syncing", viewModel.OverallStatusCaption);

        var changes = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        viewModel.PropertyChanged += (_, args) => changes.Enqueue(args.PropertyName);
        inventory.SetResult(DashboardAppInventorySnapshot.Empty);
        await AsyncAssert.EventuallyAsync(() => viewModel.HasCurrentOverviewInventory
                                               && changes.Contains(nameof(viewModel.HasCurrentOverviewInventory))
                                               && changes.Contains(nameof(viewModel.OverviewHeadline))
                                               && changes.Contains(nameof(viewModel.OverallStatusCaption)),
            "The empty inventory and updated status should be published.");

        Assert.Equal(0, viewModel.TotalManagedAppsCount);
        Assert.Equal("Active", viewModel.OverviewHeadline);
        Assert.Equal("Ok", viewModel.OverallStatusCaption);
    }

    [Fact]
    public async Task Overview_hides_stale_counts_after_inventory_failure_and_recovers_on_retry()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new DashboardAppInventorySnapshot(
                [TestSnapshots.App(ProfileKind.Personal, "com.example.alpha", "Alpha")], [])
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        await AsyncAssert.EventuallyAsync(() => viewModel.HasCurrentOverviewInventory,
            "The initial inventory should be current.");

        var inventory = new TaskCompletionSource<DashboardAppInventorySnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        services.LoadAppInventoryHandler = (_, cancellation) => inventory.Task.WaitAsync(cancellation);
        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.False(viewModel.HasCurrentOverviewInventory);
        Assert.Equal("Syncing", viewModel.OverviewHeadline);

        inventory.SetException(new InvalidOperationException("Inventory unavailable."));
        await AsyncAssert.EventuallyAsync(() => viewModel.StatusIsError,
            "The inventory failure should be reported.");
        Assert.False(viewModel.HasCurrentOverviewInventory);
        Assert.Equal(1, viewModel.TotalManagedAppsCount);
        Assert.Equal("Error", viewModel.OverallStatusCaption);

        // Saving an unrelated setting clears the general status without reloading the inventory.
        viewModel.StatusIsError = false;
        Assert.Equal("Error", viewModel.OverallStatusCaption);
        Assert.Equal("Error", viewModel.OverallStatusText);

        services.LoadAppInventoryHandler = (_, _) => Task.FromResult(DashboardAppInventorySnapshot.Empty);
        await viewModel.RefreshCommand.ExecuteAsync(null);
        await AsyncAssert.EventuallyAsync(() => viewModel.HasCurrentOverviewInventory,
            "A successful retry should make the new inventory current.");
        Assert.Equal(0, viewModel.TotalManagedAppsCount);
        Assert.False(viewModel.StatusIsError);
    }

    [Fact]
    public async Task Overview_waits_for_both_profiles_but_allows_browsing_personal_apps_while_work_is_unavailable()
    {
        var inventory = new TaskCompletionSource<DashboardAppInventorySnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(
                workProfileAvailable: false, workProfileState: WorkProfileStateKind.Unavailable),
            LoadAppInventoryHandler = (_, cancellation) => inventory.Task.WaitAsync(cancellation)
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();

        Assert.Equal("WPUnavailable", viewModel.OverviewHeadline);
        Assert.Equal("WPUnavailable", viewModel.OverallStatusCaption);
        var personal = TestSnapshots.App(ProfileKind.Personal, "com.example.personal", "Personal");
        inventory.SetResult(new DashboardAppInventorySnapshot([personal], []));
        await AsyncAssert.EventuallyAsync(() => !viewModel.IsActivityIndicatorActive && viewModel.PersonalAppsCount == 1,
            "The personal inventory should finish loading.");
        Assert.False(viewModel.HasCurrentOverviewInventory);
        Assert.Equal("WPUnavailable", viewModel.OverallStatusCaption);
        Assert.Equal(personal.PackageName, Assert.Single(viewModel.VisibleApps).PackageName);

        services.DashboardProfile = TestSnapshots.Dashboard();
        services.LoadAppInventoryHandler = (_, _) => Task.FromResult(new DashboardAppInventorySnapshot(
            [personal], [TestSnapshots.App(ProfileKind.Work, "com.example.work", "Work")]));
        await viewModel.RefreshCommand.ExecuteAsync(null);
        await AsyncAssert.EventuallyAsync(() => viewModel.HasCurrentOverviewInventory,
            "The overview should recover when both profiles are available.");
        Assert.Equal(2, viewModel.TotalManagedAppsCount);
        Assert.Equal("Ok", viewModel.OverallStatusCaption);
    }

    [Fact]
    public async Task Failed_inventory_refresh_keeps_apps_and_never_reports_updated()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new DashboardAppInventorySnapshot([], [
                TestSnapshots.App(ProfileKind.Work, "ru.fourpda.client", "4pda")
            ])
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        await AsyncAssert.EventuallyAsync(() => viewModel.HasCurrentOverviewInventory
                                               && viewModel.WorkAppsCount == 1
                                               && viewModel.StatusMessage == "Updated",
            "The initial work inventory should be available.");
        var inventory = new TaskCompletionSource<DashboardAppInventorySnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        services.LoadAppInventoryHandler = (_, cancellation) => inventory.Task.WaitAsync(cancellation);
        var statuses = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var errorMessage = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(viewModel.StatusMessage)) statuses.Enqueue(viewModel.StatusMessage);
            if (args.PropertyName == nameof(viewModel.StatusIsError) && viewModel.StatusIsError)
                errorMessage.TrySetResult(viewModel.StatusMessage);
        };

        await viewModel.RefreshCommand.ExecuteAsync(null);
        inventory.SetException(new InvalidOperationException("Work inventory unavailable."));

        Assert.Equal("LoadAppsFailed",
            await errorMessage.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal("LoadAppsFailed", viewModel.StatusMessage);
        Assert.Equal(1, viewModel.WorkAppsCount);
        Assert.DoesNotContain("Updated", statuses);
    }

    [Fact]
    public async Task A_failed_dashboard_read_publishes_the_error_message_before_the_error_notification()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            LoadModulesHandler = _ => throw new InvalidOperationException("No response.")
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        string? messageAtFailure = null;
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(viewModel.StatusIsError) && viewModel.StatusIsError)
                messageAtFailure = viewModel.StatusMessage;
        };

        await viewModel.EnsureInitializedAsync();

        Assert.Equal("UpdateState", messageAtFailure);
        Assert.Equal("Error", viewModel.OverallStatusCaption);
    }

    [Fact]
    public async Task Inventory_completion_preserves_a_newer_operation_status()
    {
        var inventory = new TaskCompletionSource<DashboardAppInventorySnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            LoadAppInventoryHandler = (_, cancellation) => inventory.Task.WaitAsync(cancellation)
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.StatusMessage = "CopyPersonalToWorkFinished";

        inventory.SetResult(new DashboardAppInventorySnapshot([], [
            TestSnapshots.App(ProfileKind.Work, "ru.fourpda.client", "4pda")
        ]));
        await AsyncAssert.EventuallyAsync(() => viewModel.WorkAppsCount == 1,
            "The inventory should be applied without replacing a newer status.");

        Assert.Equal("CopyPersonalToWorkFinished", viewModel.StatusMessage);
    }

    // Проверяет обновление счетчиков приложений при применении snapshot каталога.
    [Fact]
    public async Task Dashboard_snapshot_updates_app_counts()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new DashboardAppInventorySnapshot(
                [
                    TestSnapshots.App(ProfileKind.Personal, "com.example.alpha", "Alpha"),
                    TestSnapshots.App(ProfileKind.Personal, "com.example.beta", "Beta")
                ],
                [
                    TestSnapshots.App(ProfileKind.Work, "com.example.work", "Work")
                ])
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();

        await AsyncAssert.EventuallyAsync(
            () => viewModel.PersonalAppsCount == 2 && viewModel.WorkAppsCount == 1,
            "Inventory snapshot should be applied to dashboard counters.");
        Assert.Equal(3, viewModel.TotalManagedAppsCount);
    }

    // Проверяет возврат выбранного Work профиля на Personal, если рабочий профиль стал недоступен.
    [Fact]
    public async Task Dashboard_snapshot_resets_selected_work_profile_when_work_profile_becomes_unavailable()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(workProfileAvailable: true)
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.SelectWorkCommand.Execute(null);
        Assert.True(viewModel.IsWorkProfileSelected);

        services.DashboardProfile = TestSnapshots.Dashboard(
            workProfileAvailable: false,
            workProfileState: WorkProfileStateKind.Unavailable);

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsPersonalProfileSelected);
        Assert.False(viewModel.IsWorkProfileSelected);
    }

    // Проверяет уведомление при повторном появлении недоступного рабочего профиля.
    [Fact]
    public async Task Dashboard_snapshot_shows_recovery_when_unavailable_profile_reappears()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(
                workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.Unavailable,
                workProfileRecovery: WorkProfileRecoveryKind.DeleteWorkProfile,
                workProfileDiagnosticReason: "unavailable")
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        Assert.False(viewModel.WorkProfileRecoveryDismissed);
        Assert.True(viewModel.IsWorkProfileRecoveryVisible);
        Assert.False(viewModel.IsOnboardingVisible);

        viewModel.DismissWorkProfileRecoveryCommand.Execute(null);

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.True(viewModel.WorkProfileRecoveryDismissed);
        Assert.False(viewModel.IsWorkProfileRecoveryVisible);

        services.DashboardProfile = TestSnapshots.Dashboard(
            workProfileAvailable: true,
            workProfileState: WorkProfileStateKind.Available);

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.False(viewModel.WorkProfileRecoveryDismissed);
        Assert.False(viewModel.IsWorkProfileRecoveryVisible);
        Assert.False(viewModel.IsOnboardingVisible);

        services.DashboardProfile = TestSnapshots.Dashboard(
            workProfileAvailable: false,
            workProfileState: WorkProfileStateKind.Unavailable,
            workProfileRecovery: WorkProfileRecoveryKind.DeleteWorkProfile,
            workProfileDiagnosticReason: "unavailable-again");

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.False(viewModel.WorkProfileRecoveryDismissed);
        Assert.True(viewModel.IsWorkProfileRecoveryVisible);
        Assert.False(viewModel.IsOnboardingVisible);
        Assert.Equal("Удалите рабочий профиль", viewModel.WorkProfileRecoveryTitle);
    }

    // Проверяет, что recovery показывает простое действие без диагностического дампа Android.
    [Fact]
    public async Task Dashboard_snapshot_shows_simplified_recovery_message_without_diagnostics()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(
                workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.Unavailable,
                workProfileRecovery: WorkProfileRecoveryKind.DeleteWorkProfile,
                workProfileDiagnosticReason: "state=Unavailable; ownerCheck=Unreachable")
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();

        Assert.True(viewModel.IsWorkProfileRecoveryVisible);
        Assert.Equal("Удалите рабочий профиль", viewModel.WorkProfileRecoveryTitle);
        Assert.Equal(
            "Этот профиль недоступен или не управляется Agnosia. Удалите его в настройках Android, затем вернитесь в Agnosia и создайте рабочий профиль заново.",
            viewModel.WorkProfileRecoveryMessage);
    }

    [Fact]
    public async Task Dashboard_snapshot_shows_update_failed_recovery_message()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(
                workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.Unavailable,
                workProfileRecovery: WorkProfileRecoveryKind.UpdateFailedDeleteWorkProfile,
                workProfileDiagnosticReason: "profileUpdate=failed",
                workApps: [])
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();

        Assert.True(viewModel.IsWorkProfileRecoveryVisible);
        Assert.Equal("Обновление не удалось", viewModel.WorkProfileRecoveryTitle);
        Assert.Equal("Обновление не удалось, удалите профиль.", viewModel.WorkProfileRecoveryMessage);
    }

    [Fact]
    public async Task Dashboard_snapshot_shows_probably_deleted_recovery_and_restarts_onboarding()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(
                workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.Unavailable,
                workProfileRecovery: WorkProfileRecoveryKind.ProbablyDeletedRestartOnboarding,
                workProfileDiagnosticReason: "quietMode=True; userRunning=False")
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();

        Assert.True(viewModel.IsWorkProfileRecoveryVisible);
        Assert.True(viewModel.IsWorkProfileRecoveryOnboardingRestart);
        Assert.Equal("Рабочий профиль удалён", viewModel.WorkProfileRecoveryTitle);

        viewModel.RestartOnboardingFromWorkProfileRecoveryCommand.Execute(null);

        Assert.True(viewModel.IsOnboardingVisible);
        Assert.False(viewModel.IsWorkProfileRecoveryVisible);
    }
}
