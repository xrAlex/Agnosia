using Agnosia.Models;
using Agnosia.Unit.TestDoubles;
using Agnosia.Unit.TestSupport;
using Agnosia.ViewModels;
using Xunit;

namespace Agnosia.Unit.ViewModels;

public sealed class DashboardWorkspaceCommandTests
{
    [Theory]
    [InlineData(false, "WorkProfilePaused", "WorkProfileRetry")]
    [InlineData(true, "WorkProfilePaused", "WorkProfileRetry")]
    [InlineData(true, "InstallationCanceled", "InstallationCanceled")]
    public async Task A_resumed_work_profile_only_replaces_pause_feedback_in_the_open_app_card(
        bool move, string failure, string remaining)
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.Unavailable),
            AppInventory = new DashboardAppInventorySnapshot([TestSnapshots.App(ProfileKind.Personal)], []),
            CloneHandler = (_, _) => Task.FromResult(OperationResult.Failure(failure))
        };
        var workspace = TestWorkspaceFactory.Create(services);
        await workspace.EnsureInitializedAsync();
        await AsyncAssert.EventuallyAsync(() => workspace.VisibleApps.Count == 1, "Personal app should load.");
        var app = Assert.Single(workspace.VisibleApps);
        app.OpenControlsCommand.Execute(null);
        await (move ? app.MoveToWorkCommand : app.CloneCommand).ExecuteAsync(null);
        Assert.Equal(failure, app.OperationFeedback);
        Assert.Empty(services.UninstallRequests);

        services.DashboardProfile = TestSnapshots.Dashboard();
        await workspace.RefreshCommand.ExecuteAsync(null);

        Assert.True(workspace.WorkProfileAvailable);
        Assert.Same(app, workspace.SelectedApp);
        Assert.Equal(remaining, app.OperationFeedback);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pause_between_two_available_snapshots_keeps_an_explicit_retry_message(bool move)
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new DashboardAppInventorySnapshot([TestSnapshots.App(ProfileKind.Personal)], []),
            CloneHandler = (_, _) => Task.FromResult(OperationResult.Failure("WorkProfilePaused"))
        };
        var workspace = TestWorkspaceFactory.Create(services);
        await workspace.EnsureInitializedAsync();
        await AsyncAssert.EventuallyAsync(() => workspace.VisibleApps.Count == 1, "Personal app should load.");
        var app = Assert.Single(workspace.VisibleApps);
        app.OpenControlsCommand.Execute(null);

        await (move ? app.MoveToWorkCommand : app.CloneCommand).ExecuteAsync(null);

        Assert.True(workspace.WorkProfileAvailable);
        Assert.Equal("WorkProfileRetry", app.OperationFeedback);
        Assert.Single(services.CloneRequests);
        Assert.Empty(services.UninstallRequests);
    }

    [Fact]
    public async Task App_feedback_is_scoped_to_open_card_and_cleared_on_retry()
    {
        var services = new TestPlatformServices
        {
            LaunchHandler = (_, _) => Task.FromResult(OperationResult.Failure("VpnGuardClientMissing"))
        };
        var workspace = TestWorkspaceFactory.Create(services);
        var app = CreatePersonalApp(workspace);
        var other = CreateWorkApp(workspace);
        app.OpenControlsCommand.Execute(null);
        await app.LaunchCommand.ExecuteAsync(null);
        Assert.Equal("VpnGuardClientMissing", app.OperationFeedback);
        Assert.Null(other.OperationFeedback);

        workspace.StatusMessage = "Updated";
        Assert.Equal("VpnGuardClientMissing", app.OperationFeedback);
        services.LaunchHandler = (_, _) => Task.FromResult(OperationResult.Success(""));
        await app.LaunchCommand.ExecuteAsync(null);
        Assert.Null(app.OperationFeedback);
        app.CloseControlsCommand.Execute(null);
        app.OpenControlsCommand.Execute(null);
        Assert.Null(app.OperationFeedback);
    }

    [Fact]
    public async Task App_feedback_handles_exception_and_empty_failure()
    {
        var services = new TestPlatformServices
        {
            LaunchHandler = (_, _) => throw new InvalidOperationException()
        };
        var workspace = TestWorkspaceFactory.Create(services);
        var app = CreatePersonalApp(workspace);
        app.OpenControlsCommand.Execute(null);
        await app.LaunchCommand.ExecuteAsync(null);
        Assert.Equal("GenericOperationFailed", app.OperationFeedback);
        services.LaunchHandler = (_, _) => Task.FromResult(OperationResult.Failure(""));
        await app.LaunchCommand.ExecuteAsync(null);
        Assert.Equal("GenericOperationFailed", app.OperationFeedback);
    }

    [Fact]
    public async Task Late_app_failure_does_not_appear_in_reopened_or_other_card()
    {
        var pending = new TaskCompletionSource<OperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices { LaunchHandler = (_, _) => pending.Task };
        var workspace = TestWorkspaceFactory.Create(services);
        var app = CreatePersonalApp(workspace);
        var other = CreateWorkApp(workspace);
        app.OpenControlsCommand.Execute(null);
        var launch = app.LaunchCommand.ExecuteAsync(null);
        app.CloseControlsCommand.Execute(null);
        other.OpenControlsCommand.Execute(null);
        app.OpenControlsCommand.Execute(null);
        pending.SetResult(OperationResult.Failure("LateFailure"));
        await launch;
        Assert.Null(app.OperationFeedback);
        Assert.Null(other.OperationFeedback);
    }

    [Fact]
    public async Task Rejected_overlapping_operation_does_not_change_other_card_feedback()
    {
        var pending = new TaskCompletionSource<OperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices { LaunchHandler = (_, _) => pending.Task };
        var workspace = TestWorkspaceFactory.Create(services);
        var first = CreatePersonalApp(workspace);
        var second = CreatePersonalApp(workspace);
        first.OpenControlsCommand.Execute(null);
        var launch = first.LaunchCommand.ExecuteAsync(null);
        second.OpenControlsCommand.Execute(null);
        await second.LaunchCommand.ExecuteAsync(null);
        Assert.Null(second.OperationFeedback);
        pending.SetResult(OperationResult.Failure("FirstFailure"));
        await launch;
        Assert.Null(second.OperationFeedback);
        Assert.Null(first.OperationFeedback);
    }

    [Theory]
    [InlineData(true, "CloneRejected")]
    [InlineData(false, "WorkCopyNotConfirmed")]
    public async Task Move_failure_is_reported_in_its_card(bool cloningFails, string message)
    {
        var services = new TestPlatformServices
        {
            CloneHandler = (_, _) => Task.FromResult(
                cloningFails ? OperationResult.Failure(message) : OperationResult.Success("")),
            VerifyWorkCopyHandler = (_, _) => Task.FromResult(OperationResult.Failure(message))
        };
        var workspace = TestWorkspaceFactory.Create(services);
        var app = CreatePersonalApp(workspace);
        app.OpenControlsCommand.Execute(null);
        await app.MoveToWorkCommand.ExecuteAsync(null);
        Assert.Equal(message, app.OperationFeedback);
        Assert.Empty(services.UninstallRequests);
    }

    [Fact]
    public async Task Partial_move_without_platform_error_explains_that_the_personal_copy_remains()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            CloneHandler = (_, _) => Task.FromResult(OperationResult.Success("")),
            UninstallHandler = (_, _) => Task.FromResult(OperationResult.Failure(" "))
        };
        var workspace = TestWorkspaceFactory.Create(services);
        var app = CreatePersonalApp(workspace);
        app.OpenControlsCommand.Execute(null);
        await app.MoveToWorkCommand.ExecuteAsync(null);
        Assert.Equal("MoveSourceDeleteFailed", app.OperationFeedback);
        Assert.Equal(app.OperationFeedback, workspace.StatusMessage);
    }

    private static readonly AppCommandCase[] AppCommandCases =
    [
        new(
            "Clone",
            "CopyPersonalToWorkFinished",
            CreatePersonalApp,
            app => app.CloneCommand.ExecuteAsync(null),
            (services, exception) => services.CloneHandler = (_, _) => Throw(exception)),
        new(
            "Launch",
            "Launching",
            CreatePersonalApp,
            app => app.LaunchCommand.ExecuteAsync(null),
            (services, exception) => services.LaunchHandler = (_, _) => Throw(exception)),
        new(
            "CreateShortcut",
            "ShortcutRequested",
            CreateWorkApp,
            app => app.CreateShortcutCommand.ExecuteAsync(null),
            (services, exception) => services.CreateShortcutHandler = (_, _) => Throw(exception)),
        new(
            "ToggleFrozen",
            "Hidden",
            CreateWorkApp,
            app => app.ToggleFrozenCommand.ExecuteAsync(null),
            (services, exception) => services.SetFrozenHandler = (_, _, _) => Throw(exception)),
        new(
            "ForceFreeze",
            "ForceHidden",
            CreateWorkApp,
            app => app.ForceFreezeCommand.ExecuteAsync(null),
            (services, exception) => services.ForceFreezeHandler = (_, _) => Throw(exception)),
        new(
            "Uninstall",
            "Deleted",
            CreatePersonalApp,
            app => app.UninstallCommand.ExecuteAsync(null),
            (services, exception) => services.UninstallHandler = (_, _) => Throw(exception)),
        new(
            "ToggleInternetAccess",
            "InternetBlocked",
            CreateWorkApp,
            app => app.ToggleInternetAccessCommand.ExecuteAsync(null),
            (services, exception) => services.SetLockdownInternetAccessHandler = (_, _, _) => Throw(exception))
    ];

    public static TheoryData<AppCommandCase> AppCommandFallbacks
    {
        get
        {
            var data = new TheoryData<AppCommandCase>();
            foreach (var appCommandCase in AppCommandCases) data.Add(appCommandCase);

            return data;
        }
    }

    public static TheoryData<PermissionKind> ResumePermissionKinds =>
    [
        PermissionKind.Notifications,
        PermissionKind.UsageStats,
        PermissionKind.PackageInstall,
        PermissionKind.PersonalAllFiles,
        PermissionKind.WorkAllFiles,
        PermissionKind.Overlay
    ];

    // Проверяет цепочку move: clone, uninstall и refresh dashboard после успеха.
    [Fact]
    public async Task MoveToWorkCommand_clones_then_uninstalls_and_refreshes_dashboard()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            CloneHandler = (_, _) => Task.FromResult(OperationResult.Success("")),
            UninstallHandler = (_, _) => Task.FromResult(OperationResult.Success(""))
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        var app = CreatePersonalApp(viewModel);

        await app.MoveToWorkCommand.ExecuteAsync(null);

        Assert.Single(services.CloneRequests);
        Assert.Equal(1, services.CloneForMoveCount);
        Assert.Single(services.VerifyWorkCopyRequests);
        Assert.Single(services.UninstallRequests);
        Assert.Equal(["Clone", "VerifyWorkCopy", "Uninstall"], services.AppCommandCalls);
        Assert.Equal(1, services.DashboardProfileLoadCount);
        Assert.False(viewModel.StatusIsError);
        Assert.Equal("MovedToWork", viewModel.StatusMessage);
    }

    // Проверяет, что uninstall не вызывается, если clone для move завершился ошибкой.
    [Fact]
    public async Task MoveToWorkCommand_does_not_uninstall_when_clone_fails()
    {
        var services = new TestPlatformServices
        {
            CloneHandler = (_, _) => Task.FromResult(OperationResult.Failure("CloneRejected"))
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        var app = CreatePersonalApp(viewModel);

        await app.MoveToWorkCommand.ExecuteAsync(null);

        Assert.Single(services.CloneRequests);
        Assert.Empty(services.VerifyWorkCopyRequests);
        Assert.Empty(services.UninstallRequests);
        Assert.Equal(1, services.DashboardProfileLoadCount);
        Assert.True(viewModel.StatusIsError);
        Assert.Equal("CloneRejected", viewModel.StatusMessage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unconfirmed_install_refreshes_inventory_without_removing_personal_copy(bool move)
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new DashboardAppInventorySnapshot([], [
                TestSnapshots.App(ProfileKind.Work, "com.example.notes", "Notes")]),
            CloneHandler = (_, _) => Task.FromResult(OperationResult.Failure("InstallationResultMissing"))
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        var app = CreatePersonalApp(viewModel);

        if (move)
            await app.MoveToWorkCommand.ExecuteAsync(null);
        else
            await app.CloneCommand.ExecuteAsync(null);

        Assert.Equal(move ? 1 : 0, services.CloneForMoveCount);
        Assert.Equal(1, services.DashboardProfileLoadCount);
        await AsyncAssert.EventuallyAsync(() => viewModel.WorkAppsCount == 1,
            "The installed work copy must appear even when its completion result was lost.");
        Assert.True(viewModel.StatusIsError);
        Assert.Equal("InstallationResultMissing", viewModel.StatusMessage);
        Assert.Empty(services.UninstallRequests);
    }

    // Проверяет, что личная копия сохраняется, пока рабочий профиль независимо не подтвердит clone.
    [Fact]
    public async Task MoveToWorkCommand_does_not_uninstall_when_work_copy_is_not_confirmed()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            CloneHandler = (_, _) => Task.FromResult(OperationResult.Success("")),
            VerifyWorkCopyHandler = (_, _) => Task.FromResult(OperationResult.Failure("WorkCopyNotConfirmed"))
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        var app = CreatePersonalApp(viewModel);

        await app.MoveToWorkCommand.ExecuteAsync(null);

        Assert.Single(services.CloneRequests);
        Assert.Single(services.VerifyWorkCopyRequests);
        Assert.Empty(services.UninstallRequests);
        Assert.Equal(["Clone", "VerifyWorkCopy"], services.AppCommandCalls);
        Assert.Equal(1, services.DashboardProfileLoadCount);
        Assert.True(viewModel.StatusIsError);
        Assert.Equal("WorkCopyNotConfirmed", viewModel.StatusMessage);
    }

    // Проверяет fail-closed поведение move при исключении во время независимой проверки.
    [Fact]
    public async Task MoveToWorkCommand_does_not_uninstall_when_work_copy_verification_throws()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            CloneHandler = (_, _) => Task.FromResult(OperationResult.Success("")),
            VerifyWorkCopyHandler = (_, _) => throw new InvalidOperationException("verification unavailable")
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        var app = CreatePersonalApp(viewModel);

        await app.MoveToWorkCommand.ExecuteAsync(null);

        Assert.Single(services.VerifyWorkCopyRequests);
        Assert.Empty(services.UninstallRequests);
        Assert.Equal(1, services.DashboardProfileLoadCount);
        Assert.True(viewModel.StatusIsError);
        Assert.Equal("MoveToWorkFailed", viewModel.StatusMessage);
    }

    // Проверяет статус частичного успеха move, когда clone успешен, а uninstall упал.
    [Fact]
    public async Task MoveToWorkCommand_reports_delete_failure_after_successful_clone()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            CloneHandler = (_, _) => Task.FromResult(OperationResult.Success("")),
            UninstallHandler = (_, _) => Task.FromResult(OperationResult.Failure("DeleteRejected"))
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        var app = CreatePersonalApp(viewModel);

        await app.MoveToWorkCommand.ExecuteAsync(null);

        Assert.Single(services.CloneRequests);
        Assert.Single(services.VerifyWorkCopyRequests);
        Assert.Single(services.UninstallRequests);
        Assert.Equal(1, services.DashboardProfileLoadCount);
        Assert.True(viewModel.StatusIsError);
        Assert.Equal("MovedToWorkDeleteFailed|DeleteRejected", viewModel.StatusMessage);
    }

    // Проверяет fallback message для app-команд при Failure без текста от platform service.
    [Theory]
    [MemberData(nameof(AppCommandFallbacks))]
    public async Task App_commands_use_fallback_message_when_platform_returns_failure(
        AppCommandCase appCommandCase)
    {
        var services = new TestPlatformServices
        {
            DefaultOperationResult = OperationResult.Failure(string.Empty)
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        var app = appCommandCase.CreateApp(viewModel);

        await appCommandCase.ExecuteAsync(app);

        Assert.True(viewModel.StatusIsError);
        Assert.Equal(appCommandCase.FailureFallback, viewModel.StatusMessage);
    }

    // Проверяет общий fallback message для app-команд при exception от platform service.
    [Theory]
    [MemberData(nameof(AppCommandFallbacks))]
    public async Task App_commands_use_generic_fallback_message_when_platform_throws(
        AppCommandCase appCommandCase)
    {
        var exception = new InvalidOperationException("platform unavailable");
        var services = new TestPlatformServices();
        appCommandCase.ThrowFrom(services, exception);
        var viewModel = TestWorkspaceFactory.Create(services);
        var app = appCommandCase.CreateApp(viewModel);

        await appCommandCase.ExecuteAsync(app);

        Assert.True(viewModel.StatusIsError);
        Assert.Equal("GenericOperationFailed", viewModel.StatusMessage);
    }

    // Проверяет refresh dashboard и сохранение ошибки при stale APK сообщении.
    [Fact]
    public async Task Failed_operation_with_stale_apk_message_refreshes_and_preserves_error_hint()
    {
        var staleMessage = "APK изменился: обновите источник установки";
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            CloneHandler = (_, _) => Task.FromResult(OperationResult.Failure(staleMessage))
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        var app = CreatePersonalApp(viewModel);

        await app.CloneCommand.ExecuteAsync(null);

        Assert.Single(services.CloneRequests);
        Assert.Equal(1, services.DashboardProfileLoadCount);
        Assert.True(viewModel.StatusIsError);
        Assert.Equal(staleMessage, viewModel.StatusMessage);
    }

    // Проверяет reload permissions после успешного запроса обычного permission.
    [Fact]
    public async Task Permission_request_success_for_regular_permission_reloads_permissions()
    {
        var services = new TestPlatformServices
        {
            DefaultOperationResult = OperationResult.Success("PermissionOpened"),
            Permissions = [TestSnapshots.GrantedPermission(PermissionKind.WorkProfile)]
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        var permission = TestWorkspaceFactory.CreatePermission(
            viewModel,
            TestSnapshots.RequiredPermission(PermissionKind.WorkProfile));

        await permission.RequestCommand.ExecuteAsync(null);

        Assert.Equal([PermissionKind.WorkProfile], services.PermissionRequests);
        Assert.Equal(1, services.PermissionLoadCount);
        Assert.False(viewModel.StatusIsError);
        Assert.Equal("PermissionOpened", viewModel.StatusMessage);
        Assert.DoesNotContain(viewModel.PermissionItems, item => item.Kind == PermissionKind.WorkProfile);
    }

    // Проверяет, что устаревшая отмененная загрузка permissions не роняет команду открытия overlay.
    [Fact]
    public async Task Open_permissions_ignores_canceled_reload()
    {
        var services = new TestPlatformServices
        {
            LoadPermissionsHandler = _ => throw new OperationCanceledException()
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.OpenPermissionsCommand.ExecuteAsync(null);

        Assert.Equal(1, services.PermissionLoadCount);
        Assert.True(viewModel.IsPermissionsWindowOpen);
    }

    // Проверяет сброс resume flag после неуспешного запроса permission с отложенным refresh.
    [Fact]
    public async Task Permission_request_failure_resets_resume_refresh_flag()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            DefaultOperationResult = OperationResult.Failure("PermissionDenied"),
            Permissions = [TestSnapshots.RequiredPermission(PermissionKind.UsageStats)]
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.IsPermissionsWindowOpen = true;
        var permission = TestWorkspaceFactory.CreatePermission(
            viewModel,
            TestSnapshots.RequiredPermission(PermissionKind.UsageStats));

        await permission.RequestCommand.ExecuteAsync(null);
        viewModel.HandlePrimaryActivityResumed();

        Assert.Equal([PermissionKind.UsageStats], services.PermissionRequests);
        Assert.Equal(2, services.PermissionLoadCount);
        Assert.True(viewModel.StatusIsError);
        Assert.Equal("PermissionDenied", viewModel.StatusMessage);
    }

    // Проверяет отложенный reload до resume для permissions, открывающих системные экраны.
    [Theory]
    [MemberData(nameof(ResumePermissionKinds))]
    public async Task Permission_request_success_for_settings_permissions_defers_reload_until_resume(
        PermissionKind kind)
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            DefaultOperationResult = OperationResult.Success("PermissionOpened"),
            Permissions = [TestSnapshots.GrantedPermission(kind)]
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.IsPermissionsWindowOpen = true;
        var permission = TestWorkspaceFactory.CreatePermission(viewModel, TestSnapshots.RequiredPermission(kind));
        var permissionLoadCountBeforeRequest = services.PermissionLoadCount;

        await permission.RequestCommand.ExecuteAsync(null);

        Assert.Equal(permissionLoadCountBeforeRequest, services.PermissionLoadCount);

        var moduleLoadCountBeforeResume = services.ModuleLoadCount;
        viewModel.HandlePrimaryActivityResumed();

        await AsyncAssert.EventuallyAsync(
            () => services.PermissionLoadCount == permissionLoadCountBeforeRequest + 1,
            "Permission reload should happen after primary activity resume.");
        Assert.Equal(moduleLoadCountBeforeResume, services.ModuleLoadCount);
    }

    [Fact]
    public async Task ToggleInternetAccessCommand_updates_local_snapshot_on_success()
    {
        var services = new TestPlatformServices();
        var viewModel = TestWorkspaceFactory.Create(services);
        var app = CreateWorkApp(viewModel);

        await app.ToggleInternetAccessCommand.ExecuteAsync(null);

        var request = Assert.Single(services.SetLockdownInternetAccessRequests);
        Assert.Equal(app.PackageName, request.App.PackageName);
        Assert.True(request.Blocked);
        Assert.True(app.IsInternetBlocked);
        Assert.Equal("UnblockInternet", app.InternetAccessLabel);
        Assert.False(viewModel.StatusIsError);
        Assert.Equal("Ok", viewModel.StatusMessage);
    }

    // Проверяет переход onboarding на финальный шаг, когда все обязательные permissions выданы.
    [Fact]
    public async Task FinishOnboardingCommand_moves_permissions_to_final_when_all_required_permissions_are_granted()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            OnboardingCompleted = false,
            DefaultOperationResult = OperationResult.Success("ProvisioningFinished"),
            Permissions = TestSnapshots.RequiredOnboardingPermissions(granted: true)
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.OnboardingStep = OnboardingStep.Permissions;

        await viewModel.FinishOnboardingCommand.ExecuteAsync(null);

        Assert.Equal(0, services.CompleteOnboardingCallCount);
        Assert.True(viewModel.IsOnboardingVisible);
        Assert.True(viewModel.IsOnboardingFinalStep);
        Assert.False(viewModel.StatusIsError);
    }

    [Fact]
    public async Task CheckOnboardingWorkProfileCommand_reuses_refresh_permissions_when_profile_becomes_available()
    {
        var services = new TestPlatformServices
        {
            OnboardingCompleted = true,
            DashboardProfile = TestSnapshots.Dashboard(
                hasSetup: false,
                workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.NoWorkProfile),
            Permissions = TestSnapshots.RequiredOnboardingPermissions(granted: false)
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();

        Assert.True(viewModel.IsOnboardingWorkProfileStep);
        Assert.Equal(0, services.PermissionLoadCount);

        services.DashboardProfile = TestSnapshots.Dashboard(
            hasSetup: true,
            workProfileAvailable: true,
            workProfileState: WorkProfileStateKind.Available);

        await viewModel.CheckOnboardingWorkProfileCommand.ExecuteAsync(null);

        await AsyncAssert.EventuallyAsync(
            () => viewModel.OnboardingStep == OnboardingStep.Permissions,
            "Work-profile refresh should advance onboarding to permissions.");
        Assert.Equal(1, services.PermissionLoadCount);
        Assert.True(viewModel.IsOnboardingPermissionsStep);
    }

    // Проверяет завершение onboarding с финального шага.
    [Fact]
    public async Task FinishOnboardingCommand_completes_onboarding_from_final_step()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            OnboardingCompleted = false,
            DefaultOperationResult = OperationResult.Success("ProvisioningFinished"),
            Permissions = TestSnapshots.RequiredOnboardingPermissions(granted: true)
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.OnboardingStep = OnboardingStep.Final;

        await viewModel.FinishOnboardingCommand.ExecuteAsync(null);

        Assert.Equal(1, services.CompleteOnboardingCallCount);
        Assert.False(viewModel.IsOnboardingVisible);
        Assert.False(viewModel.StatusIsError);
        Assert.Equal("Updated", viewModel.StatusMessage);
    }

    // Проверяет ошибку onboarding, когда часть обязательных permissions не выдана.
    [Fact]
    public async Task FinishOnboardingCommand_reports_failure_when_required_permissions_are_missing()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            OnboardingCompleted = false,
            Permissions =
            [
                TestSnapshots.GrantedPermission(PermissionKind.WorkProfile),
                TestSnapshots.RequiredPermission(PermissionKind.Notifications)
            ]
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.OnboardingStep = OnboardingStep.Final;

        await viewModel.FinishOnboardingCommand.ExecuteAsync(null);

        Assert.Equal(0, services.CompleteOnboardingCallCount);
        Assert.True(viewModel.IsOnboardingVisible);
        Assert.True(viewModel.StatusIsError);
        Assert.Equal("PermissionRequestFailed", viewModel.StatusMessage);
    }

    // Проверяет, что onboarding остается открытым при ошибке CompleteOnboardingAsync.
    [Fact]
    public async Task FinishOnboardingCommand_keeps_onboarding_open_when_completion_fails()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            OnboardingCompleted = false,
            DefaultOperationResult = OperationResult.Failure("CompletionRejected"),
            Permissions = TestSnapshots.RequiredOnboardingPermissions(granted: true)
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.OnboardingStep = OnboardingStep.Final;

        await viewModel.FinishOnboardingCommand.ExecuteAsync(null);

        Assert.Equal(1, services.CompleteOnboardingCallCount);
        Assert.True(viewModel.IsOnboardingVisible);
        Assert.True(viewModel.StatusIsError);
        Assert.Equal("CompletionRejected", viewModel.StatusMessage);
    }

    // Проверяет, что рабочий профиль и модульные permissions не попадают в настройки и onboarding.
    [Fact]
    public async Task Settings_and_onboarding_permissions_exclude_module_permissions()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            OnboardingCompleted = false,
            Permissions =
            [
                .. TestSnapshots.RequiredOnboardingPermissions(granted: true),
                TestSnapshots.RequiredPermission(PermissionKind.PersonalAllFiles),
                TestSnapshots.RequiredPermission(PermissionKind.WorkAllFiles),
                TestSnapshots.RequiredPermission(PermissionKind.VpnControl),
                TestSnapshots.RequiredPermission(PermissionKind.Overlay)
            ]
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();
        await viewModel.StartOnboardingCommand.ExecuteAsync(null);

        Assert.Equal(
            viewModel.OnboardingPermissionItems.Select(item => item.Kind),
            viewModel.PermissionItems.Select(item => item.Kind));
        Assert.Equal(
            [
                PermissionKind.UsageStats,
                PermissionKind.Notifications,
                PermissionKind.PackageInstall
            ],
            viewModel.PermissionItems.Select(item => item.Kind));
        Assert.DoesNotContain(viewModel.PermissionItems, item => item.Kind == PermissionKind.PersonalAllFiles);
        Assert.DoesNotContain(viewModel.PermissionItems, item => item.Kind == PermissionKind.WorkAllFiles);
        Assert.DoesNotContain(viewModel.PermissionItems, item => item.Kind == PermissionKind.VpnControl);
        Assert.DoesNotContain(viewModel.PermissionItems, item => item.Kind == PermissionKind.Overlay);
        Assert.DoesNotContain(viewModel.OnboardingPermissionItems, item => item.Kind == PermissionKind.PersonalAllFiles);
        Assert.DoesNotContain(viewModel.OnboardingPermissionItems, item => item.Kind == PermissionKind.WorkAllFiles);
        Assert.DoesNotContain(viewModel.OnboardingPermissionItems, item => item.Kind == PermissionKind.VpnControl);
        Assert.DoesNotContain(viewModel.OnboardingPermissionItems, item => item.Kind == PermissionKind.Overlay);
        Assert.True(viewModel.AreOnboardingPermissionsGranted);
        Assert.Equal("GrantedCount|3|3", viewModel.OnboardingPermissionSummary);
        Assert.Equal("GrantedCount|3|3", viewModel.PermissionSummary);
    }

    private static AppItemViewModel CreatePersonalApp(DashboardWorkspaceViewModel owner)
    {
        return TestWorkspaceFactory.CreateApp(
            owner,
            ProfileKind.Personal,
            "com.example.notes",
            "Notes",
            isSystem: false);
    }

    private static AppItemViewModel CreateWorkApp(DashboardWorkspaceViewModel owner)
    {
        return TestWorkspaceFactory.CreateApp(
            owner,
            ProfileKind.Work,
            "com.example.work",
            "Work App");
    }

    private static Task<OperationResult> Throw(Exception exception)
    {
        return Task.FromException<OperationResult>(exception);
    }

    public sealed record AppCommandCase(
        string Name,
        string FailureFallback,
        Func<DashboardWorkspaceViewModel, AppItemViewModel> CreateApp,
        Func<AppItemViewModel, Task> ExecuteAsync,
        Action<TestPlatformServices, Exception> ThrowFrom)
    {
        public override string ToString()
        {
            return Name;
        }
    }
}
