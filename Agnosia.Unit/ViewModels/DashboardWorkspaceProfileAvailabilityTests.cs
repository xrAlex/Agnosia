using Agnosia.Models;
using Agnosia.Unit.TestDoubles;
using Agnosia.Unit.TestSupport;
using Xunit;

namespace Agnosia.Unit.ViewModels;

public sealed class DashboardWorkspaceProfileAvailabilityTests
{
    [Fact]
    public async Task Availability_broadcast_refreshes_profile_inventory_permissions_and_the_open_module_without_resume()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new DashboardAppInventorySnapshot([], [TestSnapshots.App(ProfileKind.Work)]),
            Modules = [TestSnapshots.LockdownModule(true, AgnosiaModuleState.Enabled)]
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        await AsyncAssert.EventuallyAsync(() => owner.HasCurrentOverviewInventory, "Initial inventory should load.");
        owner.SelectWorkCommand.Execute(null);
        var module = Assert.Single(owner.Modules);
        module.OpenCommand.Execute(null);
        var loads = services.PermissionLoadCount;

        services.DashboardProfile = TestSnapshots.Dashboard(workProfileAvailable: false,
            workProfileState: WorkProfileStateKind.Unavailable);
        services.Modules = [TestSnapshots.LockdownModule(true, AgnosiaModuleState.Unavailable)];
        services.AppInventory = DashboardAppInventorySnapshot.Empty;
        owner.HandleWorkProfileAvailabilityChanged();
        await AsyncAssert.EventuallyAsync(() => !owner.WorkProfileAvailable && !owner.IsDashboardRefreshing
                                               && module.State == AgnosiaModuleState.Unavailable,
            "The paused profile should invalidate the catalog and module.");
        Assert.True(owner.IsPersonalProfileSelected);
        Assert.False(owner.HasCurrentOverviewInventory);
        Assert.Same(module, owner.SelectedModule);
        Assert.True(services.PermissionLoadCount > loads);

        services.DashboardProfile = TestSnapshots.Dashboard();
        services.Modules = [TestSnapshots.LockdownModule(true, AgnosiaModuleState.Enabled)];
        services.AppInventory = new DashboardAppInventorySnapshot([], [TestSnapshots.App(ProfileKind.Work)]);
        owner.HandleWorkProfileAvailabilityChanged();
        await AsyncAssert.EventuallyAsync(() => owner.HasCurrentOverviewInventory && owner.WorkAppsCount == 1,
            "Resuming work apps should refresh the catalog even without another activity resume.");
        Assert.Same(module, owner.SelectedModule);
        Assert.Equal(AgnosiaModuleState.Enabled, module.State);
    }

    [Fact]
    public async Task New_profile_with_an_empty_inventory_replaces_the_previous_work_apps()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new DashboardAppInventorySnapshot([], [TestSnapshots.App(ProfileKind.Work)])
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        await AsyncAssert.EventuallyAsync(() => owner.HasCurrentOverviewInventory && owner.WorkAppsCount == 1,
            "Original inventory should load.");
        services.AppInventory = DashboardAppInventorySnapshot.Empty;
        owner.HandleWorkProfileAvailabilityChanged();
        await AsyncAssert.EventuallyAsync(() => owner.HasCurrentOverviewInventory && owner.WorkAppsCount == 0,
            "A new empty work profile must not keep the previous profile's apps.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_profile_change_never_reuses_an_older_permission_dialog_query(bool oldReadFails)
    {
        var services = new TestPlatformServices { DashboardProfile = TestSnapshots.Dashboard() };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        var reads = 0;
        var overlap = false;
        var observed = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        owner.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(owner.PermissionSummary))
                observed.Enqueue(owner.PermissionItems.Any(item => item.IsGranted));
        };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new TaskCompletionSource<IReadOnlyList<PermissionSnapshot>>(TaskCreationOptions.RunContinuationsAsynchronously);
        services.LoadPermissionsHandler = _ =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                started.SetResult();
                return old.Task;
            }

            overlap = !old.Task.IsCompleted;
            return Task.FromResult<IReadOnlyList<PermissionSnapshot>>(
                [TestSnapshots.Permission(PermissionKind.UsageStats, false, false)]);
        };
        var dialog = owner.OpenPermissionsCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        services.DashboardProfile = TestSnapshots.Dashboard(workProfileAvailable: false,
            workProfileState: WorkProfileStateKind.Unavailable);
        owner.HandleWorkProfileAvailabilityChanged();
        await AsyncAssert.EventuallyAsync(() => services.DashboardProfileLoadCount == 2,
            "The profile should be checked even if a permission dialog is loading.");
        if (oldReadFails) old.SetException(new InvalidOperationException("Old profile stopped"));
        else old.SetResult([TestSnapshots.GrantedPermission(PermissionKind.UsageStats)]);
        await dialog;
        await AsyncAssert.EventuallyAsync(() => !owner.IsDashboardRefreshing,
            "The current profile should finish loading.");

        Assert.False(overlap);
        Assert.Equal(2, reads);
        Assert.False(owner.WorkProfileAvailable);
        Assert.False(owner.StatusIsError);
        Assert.False(Assert.Single(owner.PermissionItems).IsGranted);
        Assert.DoesNotContain(true, observed);
    }

    [Fact]
    public async Task A_new_action_waits_for_current_permissions_instead_of_joining_a_stale_dialog_refresh()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            OnboardingCompleted = false,
            Permissions = TestSnapshots.RequiredOnboardingPermissions(granted: true)
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        owner.OnboardingStep = OnboardingStep.Final;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new TaskCompletionSource<IReadOnlyList<PermissionSnapshot>>(TaskCreationOptions.RunContinuationsAsynchronously);
        services.LoadPermissionsHandler = _ =>
        {
            started.TrySetResult();
            return old.Task;
        };
        var dialog = owner.OpenPermissionsCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        services.LoadPermissionsHandler = null;
        owner.HandleWorkProfileAvailabilityChanged();
        var finish = owner.FinishOnboardingCommand.ExecuteAsync(null);
        old.SetResult(TestSnapshots.RequiredOnboardingPermissions(granted: false));
        await Task.WhenAll(dialog, finish).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(1, services.CompleteOnboardingCallCount);
        Assert.False(owner.IsOnboardingVisible);
    }

    [Fact]
    public async Task Profile_changes_during_an_app_action_wait_and_trigger_one_follow_up_read()
    {
        var action = new TaskCompletionSource<OperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            LaunchHandler = (_, _) => action.Task
        };
        var owner = TestWorkspaceFactory.Create(services);
        owner.HandleWorkProfileAvailabilityChanged();
        Assert.Equal(0, services.DashboardProfileLoadCount);
        await owner.EnsureInitializedAsync();
        var app = TestWorkspaceFactory.CreateApp(owner);
        var launch = app.LaunchCommand.ExecuteAsync(null);
        services.DashboardProfile = TestSnapshots.Dashboard(workProfileAvailable: false,
            workProfileState: WorkProfileStateKind.Unavailable);
        owner.HandleWorkProfileAvailabilityChanged();
        owner.HandleWorkProfileAvailabilityChanged();
        Assert.Equal(1, services.DashboardProfileLoadCount);
        action.SetResult(OperationResult.Success("Ok"));
        await launch;

        await AsyncAssert.EventuallyAsync(() => !owner.WorkProfileAvailable && !owner.IsDashboardRefreshing,
            "The profile change should be applied after the app action finishes.");
        Assert.Equal(2, services.DashboardProfileLoadCount);
    }
}
