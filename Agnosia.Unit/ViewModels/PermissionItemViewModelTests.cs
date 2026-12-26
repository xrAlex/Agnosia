using Agnosia.Models;
using Agnosia.Unit.TestDoubles;
using Agnosia.Unit.TestSupport;
using Agnosia.ViewModels;
using Xunit;

namespace Agnosia.Unit.ViewModels;

public sealed class PermissionItemViewModelTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pausing_work_apps_does_not_turn_unchecked_permissions_into_denials(bool notificationsGranted)
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.Unavailable),
            Permissions =
            [
                TestSnapshots.Permission(PermissionKind.Notifications, notificationsGranted, !notificationsGranted),
                TestSnapshots.Permission(PermissionKind.UsageStats, false, false),
                TestSnapshots.Permission(PermissionKind.PackageInstall, false, false)
            ]
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();

        Assert.False(owner.AreOnboardingPermissionsGranted);
        Assert.Equal("CheckedCount|1|3", owner.PermissionSummary);
        Assert.Equal(owner.PermissionSummary, owner.OnboardingPermissionSummary);
        Assert.Equal(!notificationsGranted, owner.IsPermissionWarningVisible);
        Assert.Equal(notificationsGranted ? "1/1" : "0/1", owner.PermissionStateValue);
        Assert.Equal(notificationsGranted ? "Не выдано 0" : "Не выдано 1", owner.PermissionStateSupportText);
        var personal = owner.PermissionItems.Single(item => item.Kind == PermissionKind.Notifications);
        Assert.Equal(notificationsGranted ? "Granted" : "ActionRequired", personal.StatusLabel);
        Assert.Equal(!notificationsGranted, personal.RequestCommand.CanExecute(null));
        foreach (var item in owner.PermissionItems.Where(item => item.Kind != PermissionKind.Notifications))
        {
            Assert.Equal("Unavailable", item.StatusLabel);
            Assert.Contains("профиль", item.Description);
            Assert.False(item.RestrictedSettingsHelp.IsVisible);
            Assert.False(item.RequestCommand.CanExecute(null));
        }

        services.DashboardProfile = TestSnapshots.Dashboard();
        services.Permissions = TestSnapshots.RequiredOnboardingPermissions(granted: true);
        await owner.RefreshCommand.ExecuteAsync(null);
        Assert.True(owner.AreOnboardingPermissionsGranted);
        Assert.Equal("GrantedCount|3|3", owner.PermissionSummary);
        Assert.False(owner.IsPermissionWarningVisible);
    }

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
    [InlineData(PermissionKind.Overlay, true, true, false)]
    [InlineData(PermissionKind.Overlay, false, false, true)]
    [InlineData(PermissionKind.UsageStats, false, false, false)]
    public void Module_help_cannot_start_a_disabled_permission_request(
        PermissionKind kind, bool granted, bool canRequest, bool helpVisible)
    {
        var requirement = AgnosiaModuleRequirementFactory.FromPermission(
            TestSnapshots.Permission(kind, granted, canRequest));
        var item = new AgnosiaModuleRequirementViewModel(TestWorkspaceFactory.Create(), requirement);

        Assert.False(item.CanRequest);
        Assert.Equal(helpVisible, item.RestrictedSettingsHelp.IsVisible);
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
