using System.Collections.Specialized;
using Agnosia.Models;
using Agnosia.Unit.TestDoubles;
using Agnosia.Unit.TestSupport;
using Agnosia.ViewModels;
using Xunit;

namespace Agnosia.Unit.ViewModels;

public sealed class DashboardWorkspaceRecoveryTests
{
    [Fact]
    public async Task Finish_onboarding_shares_permission_read_with_in_progress_dashboard_refresh()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            OnboardingCompleted = false,
            Permissions = TestSnapshots.RequiredOnboardingPermissions(granted: true)
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.OnboardingStep = OnboardingStep.Final;
        var initialLoadCount = services.PermissionLoadCount;
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var permissions = new TaskCompletionSource<IReadOnlyList<PermissionSnapshot>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        services.LoadPermissionsHandler = _ =>
        {
            readStarted.TrySetResult();
            return permissions.Task;
        };

        var refresh = viewModel.RefreshCommand.ExecuteAsync(null);
        await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var finish = viewModel.FinishOnboardingCommand.ExecuteAsync(null);
        permissions.SetResult(services.Permissions);
        await Task.WhenAll(refresh, finish).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(initialLoadCount + 1, services.PermissionLoadCount);
    }

    [Fact]
    public async Task Finish_onboarding_shows_progress_and_blocks_resume_refresh_during_permission_read()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            OnboardingCompleted = false,
            Permissions = TestSnapshots.RequiredOnboardingPermissions(granted: true)
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.OnboardingStep = OnboardingStep.Final;
        var initialProfileLoadCount = services.DashboardProfileLoadCount;
        var permissions = new TaskCompletionSource<IReadOnlyList<PermissionSnapshot>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        services.LoadPermissionsHandler = _ => permissions.Task;

        var finish = viewModel.FinishOnboardingCommand.ExecuteAsync(null);
        try
        {
            Assert.True(viewModel.IsOperationActive);
            viewModel.HandlePrimaryActivityResumed();
            Assert.Equal(initialProfileLoadCount, services.DashboardProfileLoadCount);
        }
        finally
        {
            permissions.SetResult(services.Permissions);
            await finish.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        Assert.False(viewModel.IsOperationActive);
        Assert.Equal(initialProfileLoadCount + 1, services.DashboardProfileLoadCount);
        Assert.Equal(1, services.CompleteOnboardingCallCount);
        Assert.False(viewModel.IsOnboardingVisible);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_permission_read_does_not_complete_onboarding_using_stale_grants(bool canceled)
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            OnboardingCompleted = false,
            Permissions = TestSnapshots.RequiredOnboardingPermissions(granted: true)
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.OnboardingStep = OnboardingStep.Final;
        services.LoadPermissionsHandler = _ => Task.FromException<IReadOnlyList<PermissionSnapshot>>(
            canceled ? new OperationCanceledException() : new InvalidOperationException());

        await viewModel.OpenPermissionsCommand.ExecuteAsync(null);
        await viewModel.FinishOnboardingCommand.ExecuteAsync(null);

        Assert.True(viewModel.StatusIsError);
        Assert.True(viewModel.IsOnboardingVisible);
        Assert.Equal(0, services.CompleteOnboardingCallCount);
    }

    [Fact]
    public async Task Module_failure_preserves_state_when_reloading_also_fails()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.FileShuttleModule()]
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        var module = Assert.Single(viewModel.Modules);
        services.SetModuleEnabledHandler = (_, _, _) => Task.FromException<OperationResult>(new InvalidOperationException());
        services.LoadModulesHandler = _ => Task.FromException<IReadOnlyList<AgnosiaModuleSnapshot>>(new InvalidOperationException());

        await module.ToggleEnabledCommand.ExecuteAsync(null);

        Assert.True(viewModel.StatusIsError);
        Assert.Same(module, Assert.Single(viewModel.Modules));
        services.LoadModulesHandler = null;
        viewModel.HandlePrimaryActivityResumed();
        await AsyncAssert.EventuallyAsync(() => !viewModel.StatusIsError, "Resume should recover module state.");
    }

    [Fact]
    public async Task Permission_refresh_never_publishes_a_partial_onboarding_list()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Permissions = TestSnapshots.RequiredOnboardingPermissions(granted: false)
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        var initial = viewModel.OnboardingPermissionItems;
        var observed = new List<string>();
        ((INotifyCollectionChanged)viewModel.PermissionItems).CollectionChanged += (_, _) =>
            observed.Add(viewModel.OnboardingPermissionSummary);

        services.Permissions = TestSnapshots.RequiredOnboardingPermissions(granted: true);
        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.NotEmpty(observed);
        Assert.All(observed, value => Assert.True(value is "GrantedCount|0|3" or "GrantedCount|3|3", value));
        Assert.All(initial, permission => Assert.False(permission.IsGranted));
        Assert.Equal("GrantedCount|3|3", viewModel.OnboardingPermissionSummary);
        Assert.Equal(viewModel.PermissionSummary, viewModel.OnboardingPermissionSummary);
        Assert.True(viewModel.AreOnboardingPermissionsGranted);
    }

    [Fact]
    public async Task Resume_retries_permission_refresh_after_transient_failure()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Permissions = TestSnapshots.RequiredOnboardingPermissions(granted: false)
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.IsPermissionsWindowOpen = true;
        var permission = TestWorkspaceFactory.CreatePermission(
            viewModel, TestSnapshots.RequiredPermission(PermissionKind.UsageStats));
        await permission.RequestCommand.ExecuteAsync(null);
        services.LoadPermissionsHandler = _ => Task.FromException<IReadOnlyList<PermissionSnapshot>>(
            new InvalidOperationException("Temporary permission query failure"));
        viewModel.HandlePrimaryActivityResumed();
        await AsyncAssert.EventuallyAsync(() => viewModel.StatusIsError, "Permission refresh should report its failure.");
        services.LoadPermissionsHandler = null;
        services.Permissions = TestSnapshots.RequiredOnboardingPermissions(granted: true);

        viewModel.HandlePrimaryActivityResumed();

        await AsyncAssert.EventuallyAsync(
            () => !viewModel.StatusIsError && viewModel.OnboardingPermissionSummary == "GrantedCount|3|3",
            "A subsequent resume should retry a failed permission refresh.");
    }

    [Fact]
    public async Task Permission_resume_waits_for_request_before_reloading_authoritative_permissions()
    {
        var completion = new TaskCompletionSource<OperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Permissions = TestSnapshots.RequiredOnboardingPermissions(granted: false),
            RequestPermissionHandler = (_, _) => completion.Task
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.IsPermissionsWindowOpen = true;
        var permission = TestWorkspaceFactory.CreatePermission(
            viewModel, TestSnapshots.RequiredPermission(PermissionKind.UsageStats));
        var loads = services.PermissionLoadCount;
        var request = permission.RequestCommand.ExecuteAsync(null);

        viewModel.HandlePrimaryActivityResumed();
        services.Permissions = TestSnapshots.RequiredOnboardingPermissions(granted: true);
        completion.SetResult(OperationResult.Success("PermissionOpened"));
        await request;

        await AsyncAssert.EventuallyAsync(
            () => viewModel.OnboardingPermissionSummary == "GrantedCount|3|3",
            "The permission result must complete before resume refresh reads the granted state.");
        Assert.Equal(loads + 1, services.PermissionLoadCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_refresh_keeps_last_complete_profile_and_permissions(bool canceled)
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(workProfileAvailable: true),
            Permissions = TestSnapshots.RequiredOnboardingPermissions(granted: true)
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.SelectWorkCommand.Execute(null);
        services.DashboardProfile = TestSnapshots.Dashboard(
            workProfileAvailable: false, workProfileState: WorkProfileStateKind.Unavailable);
        services.LoadPermissionsHandler = _ => Task.FromException<IReadOnlyList<PermissionSnapshot>>(
            canceled ? new OperationCanceledException() : new InvalidOperationException("Transient failure"));

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.True(viewModel.StatusIsError);
        Assert.True(viewModel.WorkProfileAvailable);
        Assert.True(viewModel.IsWorkProfileSelected);
        Assert.Equal("GrantedCount|3|3", viewModel.OnboardingPermissionSummary);
    }

    [Fact]
    public async Task Resume_recovers_after_failed_initial_refresh()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(workProfileAvailable: true),
            Permissions = TestSnapshots.RequiredOnboardingPermissions(granted: true),
            LoadPermissionsHandler = _ => Task.FromException<IReadOnlyList<PermissionSnapshot>>(
                new InvalidOperationException("Transient failure"))
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        Assert.True(viewModel.StatusIsError);
        var permissionLoads = services.PermissionLoadCount;
        services.LoadPermissionsHandler = null;

        viewModel.HandlePrimaryActivityResumed();

        await AsyncAssert.EventuallyAsync(
            () => services.PermissionLoadCount > permissionLoads
                  && !viewModel.IsDashboardRefreshing
                  && !viewModel.StatusIsError,
            "Resume should recover the dashboard after a transient refresh failure.");
        Assert.Equal("GrantedCount|3|3", viewModel.OnboardingPermissionSummary);
        Assert.True(viewModel.WorkProfileAvailable);
    }
}
