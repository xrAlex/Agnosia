using Agnosia.Models;
using Agnosia.Unit.TestDoubles;
using Agnosia.Unit.TestSupport;
using Agnosia.ViewModels;
using Xunit;

namespace Agnosia.Unit.ViewModels;

public sealed class PermissionItemViewModelTests
{
    [Fact]
    public async Task File_shuttle_respects_work_profile_permission_availability_and_allows_personal_requests()
    {
        static AgnosiaModuleRequirement Files(PermissionKind kind, bool canRequest) =>
            AgnosiaModuleRequirementFactory.FromPermission(TestSnapshots.Permission(kind, false, canRequest));

        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.Unavailable),
            Modules = [TestSnapshots.FileShuttleModule(requirements:
                [Files(PermissionKind.PersonalAllFiles, true), Files(PermissionKind.WorkAllFiles, false)])]
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        var module = Assert.Single(owner.Modules);
        module.OpenCommand.Execute(null);
        var work = module.Requirements.Single(item => item.PermissionKind == PermissionKind.WorkAllFiles);
        Assert.False(work.CanRequest);
        Assert.False(work.RequestCommand.CanExecute(null));
        Assert.Contains("профиль", work.Description);
        await work.RequestCommand.ExecuteAsync(null);
        Assert.Empty(services.PermissionRequests);

        var personal = module.Requirements.Single(item => item.PermissionKind == PermissionKind.PersonalAllFiles);
        Assert.True(personal.RequestCommand.CanExecute(null));
        await personal.RequestCommand.ExecuteAsync(null);
        Assert.Equal([PermissionKind.PersonalAllFiles], services.PermissionRequests);

        services.DashboardProfile = TestSnapshots.Dashboard();
        services.Modules = [TestSnapshots.FileShuttleModule(requirements: [Files(PermissionKind.WorkAllFiles, true)])];
        await owner.RefreshCommand.ExecuteAsync(null);
        var resumed = Assert.Single(module.Requirements);
        Assert.True(resumed.RequestCommand.CanExecute(null));
        await resumed.RequestCommand.ExecuteAsync(null);
        Assert.Equal([PermissionKind.PersonalAllFiles, PermissionKind.WorkAllFiles], services.PermissionRequests);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Module_help_cannot_start_a_disabled_permission_request(bool granted, bool canRequest)
    {
        var requirement = AgnosiaModuleRequirementFactory.FromPermission(
            TestSnapshots.Permission(PermissionKind.Overlay, granted, canRequest));
        var item = new AgnosiaModuleRequirementViewModel(TestWorkspaceFactory.Create(), requirement);

        Assert.False(item.CanRequest);
        Assert.False(item.RestrictedSettingsHelp.OpenSettingsCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(PermissionKind.UsageStats)]
    public async Task App_settings_return_refreshes_permission_without_reloading_apps(PermissionKind kind)
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Permissions = [TestSnapshots.RequiredPermission(kind)]
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        owner.IsPermissionsWindowOpen = true;
        var item = TestWorkspaceFactory.CreatePermission(owner, TestSnapshots.RequiredPermission(kind));
        var permissionLoads = services.PermissionLoadCount;
        var appLoads = services.AppInventoryLoadCount;

        await item.RestrictedSettingsHelp.OpenSettingsCommand.ExecuteAsync(null);

        Assert.Equal(permissionLoads, services.PermissionLoadCount);
        Assert.False(item.IsGranted);
        var permissionApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.PropertyChanged += (_, args) =>
        {
            // The test dispatcher executes on the worker; inspect the collection on its mutation thread.
            if (args.PropertyName == nameof(owner.PermissionSummary)
                && owner.PermissionItems.Any(permission => permission.Kind == kind && permission.IsGranted))
                permissionApplied.TrySetResult();
        };
        services.Permissions = [TestSnapshots.GrantedPermission(kind)];
        owner.HandlePrimaryActivityResumed();

        await permissionApplied.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(permissionLoads + 1, services.PermissionLoadCount);
        Assert.Equal(appLoads, services.AppInventoryLoadCount);
    }

    // Проверяет запрет запроса уже выданного разрешения.
    [Fact]
    public void Granted_permission_cannot_be_requested()
    {
        var item = CreateItem(TestSnapshots.GrantedPermission(PermissionKind.Notifications));

        Assert.True(item.IsGranted);
        Assert.False(item.CanRequest);
        Assert.False(item.RequestCommand.CanExecute(null));
    }

    // Проверяет, что command не вызывает owner, когда запрос разрешения запрещен.
    [Fact]
    public async Task RequestCommand_does_not_call_owner_when_request_is_forbidden()
    {
        var services = new TestPlatformServices();
        var owner = TestWorkspaceFactory.Create(services);
        var item = TestWorkspaceFactory.CreatePermission(
            owner,
            PermissionKind.PackageInstall,
            isGranted: false,
            canRequest: false);

        await item.RequestCommand.ExecuteAsync(null);

        Assert.False(item.CanRequest);
        Assert.Equal(0, services.RequestPermissionCallCount);
    }

    private static PermissionItemViewModel CreateItem(PermissionSnapshot snapshot)
    {
        return TestWorkspaceFactory.CreatePermission(TestWorkspaceFactory.Create(), snapshot);
    }
}
