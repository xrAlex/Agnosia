using Agnosia.Models;
using Agnosia.Unit.TestDoubles;
using Agnosia.Unit.TestSupport;
using Agnosia.ViewModels;
using Xunit;

namespace Agnosia.Unit.ViewModels;

public sealed class DashboardWorkspaceScenarioTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Apk_picker_only_runs_in_work_tab_and_reports_its_result_without_selecting_an_app(bool success)
    {
        var calls = 0;
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            InstallWorkApkHandler = () =>
            {
                calls++;
                return Task.FromResult(new OperationResult(success, "APK result"));
            }
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        owner.SelectPersonalCommand.Execute(null);
        await owner.InstallWorkApkCommand.ExecuteAsync(null);
        Assert.Equal(0, calls);
        owner.SelectWorkCommand.Execute(null);
        await owner.InstallWorkApkCommand.ExecuteAsync(null);
        Assert.Equal(1, calls);
        Assert.Equal("APK result", owner.ApkInstallFeedback);
        Assert.Null(owner.SelectedApp);
        owner.SelectPersonalCommand.Execute(null);
        Assert.False(owner.HasApkInstallFeedback);
    }

    [Fact]
    public async Task Permission_change_refreshes_risk_without_reopening_details()
    {
        var snapshot = TestSnapshots.App(ProfileKind.Work, permissionRiskLevel: AppPermissionRiskLevel.Critical);
        var services = new TestPlatformServices
        {
            AppPermissions = [new("android.permission.CAMERA", "Камера", null, AppPermissionKind.Runtime, AppPermissionState.Granted, true, null)],
            AppInventory = new([], [snapshot with { PermissionRiskLevel = AppPermissionRiskLevel.Safe }])
        };
        var owner = TestWorkspaceFactory.Create(services);
        var app = TestWorkspaceFactory.CreateApp(owner, snapshot);
        await app.Permissions.RefreshCommand.ExecuteAsync(null);
        await app.Permissions.ChangePolicyCommand.ExecuteAsync(app.Permissions.Items[0]);
        Assert.Equal(AppPermissionRiskLevel.Safe, app.PermissionRiskLevel);
        Assert.Equal(0, services.AppInventoryLoadCount);
        Assert.Equal([(snapshot.PackageName, false)], services.AppRiskRequests);
    }

    // Проверяет копирование личного приложения в рабочий профиль и refresh состояния.
    [Fact]
    public async Task CloneCommand_copies_personal_app_to_work_profile_and_refreshes_dashboard()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(
                hasSetup: false,
                workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.NoWorkProfile),
            DefaultOperationResult = OperationResult.Success(string.Empty)
        };
        var owner = TestWorkspaceFactory.Create(services);
        var app = TestWorkspaceFactory.CreateApp(
            owner,
            ProfileKind.Personal,
            "com.example.notes",
            "Notes",
            isSystem: false);

        await app.CloneCommand.ExecuteAsync(null);

        var request = Assert.Single(services.CloneRequests);
        Assert.Equal("com.example.notes", request.PackageName);
        Assert.Equal(ProfileKind.Personal, request.Profile);
        Assert.Empty(services.UninstallRequests);
        Assert.Equal(1, services.DashboardProfileLoadCount);
        Assert.False(owner.StatusIsError);
    }

    // Проверяет запрос создания ярлыка для приложения рабочего профиля.
    [Fact]
    public async Task CreateShortcutCommand_requests_shortcut_for_work_profile_app()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(
                hasSetup: false,
                workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.NoWorkProfile),
            DefaultOperationResult = OperationResult.Success("Shortcut requested")
        };
        var owner = TestWorkspaceFactory.Create(services);
        var app = TestWorkspaceFactory.CreateApp(
            owner,
            ProfileKind.Work,
            "com.example.work",
            "Work App",
            isHidden: true,
            canLaunch: false);

        await app.CreateShortcutCommand.ExecuteAsync(null);

        var request = Assert.Single(services.CreateShortcutRequests);
        Assert.Equal("com.example.work", request.PackageName);
        Assert.Equal(ProfileKind.Work, request.Profile);
        Assert.True(app.ShowWorkControls);
        Assert.False(owner.StatusIsError);
    }

    // Проверяет, что service-only пакет рабочего профиля нельзя запустить как обычное приложение.
    [Fact]
    public void LaunchCommand_rejects_hidden_work_profile_app_without_front_door_activity()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(
                hasSetup: false,
                workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.NoWorkProfile),
            DefaultOperationResult = OperationResult.Success("Launching")
        };
        var owner = TestWorkspaceFactory.Create(services);
        var app = TestWorkspaceFactory.CreateApp(
            owner,
            ProfileKind.Work,
            "com.example.hidden",
            "Hidden Work App",
            isHidden: true,
            canLaunch: false);

        Assert.Empty(services.LaunchRequests);
        Assert.False(app.ShowLaunch);
        Assert.False(app.LaunchCommand.CanExecute(null));
        Assert.False(owner.StatusIsError);
    }

    // Проверяет состояние VM при включении отключения VPN перед запуском и автозапуска после freeze.
    [Fact]
    public void Vpn_settings_update_disable_before_work_launch_and_enable_after_freeze_state()
    {
        var services = new TestPlatformServices();
        var viewModel = TestWorkspaceFactory.Create(services);

        viewModel.DisableVpnBeforeWorkLaunch = true;
        viewModel.EnableVpnAfterWorkFreeze = true;
        SelectVpnAfterFreezeClient(viewModel, VpnAutomationClientKind.Tunguska);
        viewModel.TunguskaAutomationToken = "unit-token";

        Assert.True(viewModel.DisableVpnBeforeWorkLaunch);
        Assert.True(viewModel.EnableVpnAfterWorkFreeze);
        Assert.Equal("unit-token", viewModel.TunguskaAutomationToken);
        Assert.True(IsVpnAfterFreezeClientSelected(viewModel, VpnAutomationClientKind.Tunguska));
        Assert.True(viewModel.IsTunguskaAutomationTokenVisible);
        Assert.False(viewModel.IsToggleOnlyVpnAfterFreezeWarningVisible);
        Assert.Empty(services.SavedSettings);
    }

    // Проверяет warning для VPN-клиентов, у которых есть только toggle-команда.
    [Fact]
    public async Task Toggle_only_vpn_clients_show_warning_when_enable_after_freeze_is_on()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(
                hasSetup: false,
                workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.NoWorkProfile)
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();

        viewModel.EnableVpnAfterWorkFreeze = true;
        SelectVpnAfterFreezeClient(viewModel, VpnAutomationClientKind.Happ);

        Assert.True(IsVpnAfterFreezeClientSelected(viewModel, VpnAutomationClientKind.Happ));
        Assert.True(viewModel.IsToggleOnlyVpnAfterFreezeWarningVisible);
        Assert.False(viewModel.IsTunguskaAutomationTokenVisible);
    }

    [Theory]
    [InlineData(VpnAutomationClientKind.V2RayNg, "v2rayNG")]
    [InlineData(VpnAutomationClientKind.OlcNg, "olcng")]
    [InlineData(VpnAutomationClientKind.V2RayTun, "v2RayTun")]
    [InlineData(VpnAutomationClientKind.LxBox, "L×Box")]
    [InlineData(VpnAutomationClientKind.Karing, "Karing")]
    [InlineData(VpnAutomationClientKind.WgTunnel, "WG Tunnel")]
    [InlineData(VpnAutomationClientKind.Throne, "Throne")]
    [InlineData(VpnAutomationClientKind.RawlineMobile, "RawlineMobile")]
    public void New_vpn_clients_can_be_selected_without_toggle_warning(
        VpnAutomationClientKind kind,
        string displayName)
    {
        var viewModel = TestWorkspaceFactory.Create(new TestPlatformServices());
        viewModel.EnableVpnAfterWorkFreeze = true;

        var option = viewModel.VpnAfterFreezeClientOptions.Single(option => option.Kind == kind);
        Assert.Equal(displayName, option.DisplayName);
        option.SelectCommand.Execute(null);

        Assert.True(option.IsSelected);
        Assert.False(viewModel.IsToggleOnlyVpnAfterFreezeWarningVisible);
    }

    [Fact]
    public void Fdroid_variants_share_their_clients_ui_option()
    {
        var options = TestWorkspaceFactory.Create(new TestPlatformServices()).VpnAfterFreezeClientOptions;

        Assert.DoesNotContain(options, option => option.Kind == VpnAutomationClientKind.V2RayNgFdroid);
        Assert.DoesNotContain(options, option => option.Kind == VpnAutomationClientKind.OlcNgFdroid);
        Assert.Single(options, option => option.Kind == VpnAutomationClientKind.V2RayNg);
        Assert.Single(options, option => option.Kind == VpnAutomationClientKind.OlcNg);
    }

    private static void SelectVpnAfterFreezeClient(
        DashboardWorkspaceViewModel viewModel,
        VpnAutomationClientKind kind)
    {
        var option = viewModel.VpnAfterFreezeClientOptions.Single(option => option.Kind == kind);
        option.SelectCommand.Execute(null);
    }

    private static bool IsVpnAfterFreezeClientSelected(
        DashboardWorkspaceViewModel viewModel,
        VpnAutomationClientKind kind)
    {
        return viewModel.VpnAfterFreezeClientOptions.Single(option => option.Kind == kind).IsSelected;
    }

    // Проверяет уведомление при недоступном ранее настроенном рабочем профиле.
    [Fact]
    public async Task EnsureInitializedAsync_shows_recovery_for_unavailable_work_profile()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(
                hasSetup: true,
                workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.Unavailable,
                workProfileRecovery: WorkProfileRecoveryKind.DeleteWorkProfile,
                workProfileDiagnosticReason: "profile is unavailable")
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();

        Assert.True(viewModel.HasSetup);
        Assert.False(viewModel.WorkProfileAvailable);
        Assert.Equal("Unavailable", viewModel.WorkProfileStatusText);
        Assert.True(viewModel.IsWorkProfileRecoveryVisible);
        Assert.False(viewModel.IsOnboardingVisible);
        Assert.Equal("Удалите рабочий профиль", viewModel.WorkProfileRecoveryTitle);
        Assert.Equal(
            "Этот профиль недоступен или не управляется Agnosia. Удалите его в настройках Android, затем вернитесь в Agnosia и создайте рабочий профиль заново.",
            viewModel.WorkProfileRecoveryMessage);
        Assert.False(viewModel.CanContinueOnboardingFromWorkProfile);
    }

    [Fact]
    public async Task HandlePrimaryActivityResumed_refreshes_dashboard_after_initialization()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(
                workProfileAvailable: true,
                workProfileState: WorkProfileStateKind.Available)
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        var initialLoads = services.DashboardProfileLoadCount;

        services.DashboardProfile = TestSnapshots.Dashboard(
            workProfileAvailable: false,
            workProfileState: WorkProfileStateKind.Unavailable,
            workProfileRecovery: WorkProfileRecoveryKind.DeleteWorkProfile);

        viewModel.HandlePrimaryActivityResumed();

        await AsyncAssert.EventuallyAsync(
            () => services.DashboardProfileLoadCount > initialLoads && viewModel.IsWorkProfileRecoveryVisible,
            "Resume should refresh dashboard state.");
    }

    // Проверяет уведомление на первом запуске, если Android уже содержит чужой рабочий профиль.
    [Fact]
    public async Task EnsureInitializedAsync_shows_recovery_for_foreign_work_profile_on_first_launch()
    {
        var services = new TestPlatformServices
        {
            OnboardingCompleted = false,
            DashboardProfile = TestSnapshots.Dashboard(
                hasSetup: true,
                workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.Unavailable,
                workProfileRecovery: WorkProfileRecoveryKind.DeleteWorkProfile,
                workProfileDiagnosticReason: "foreign profile")
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();

        Assert.True(viewModel.IsOnboardingVisible);
        Assert.True(viewModel.IsWorkProfileRecoveryVisible);
        Assert.Equal("Удалите рабочий профиль", viewModel.WorkProfileRecoveryTitle);
    }

    // Проверяет старт онбординга на поддержанном устройстве без рабочего профиля.
    [Fact]
    public async Task EnsureInitializedAsync_starts_onboarding_for_supported_device_without_work_profile()
    {
        var services = new TestPlatformServices
        {
            OnboardingCompleted = true,
            DashboardProfile = TestSnapshots.Dashboard(
                hasSetup: false,
                workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.NoWorkProfile)
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();

        Assert.True(viewModel.IsOnboardingVisible);
        Assert.True(viewModel.IsOnboardingWorkProfileStep);
        Assert.Equal("2", viewModel.OnboardingStepLabel);
        Assert.False(viewModel.IsWorkProfileRecoveryVisible);
        Assert.True(viewModel.CanStartProvisioning);
    }

    // Проверяет вызов platform provisioning, когда setup можно начать.
    [Fact]
    public async Task StartProvisioningCommand_calls_onboarding_service_when_device_can_start_setup()
    {
        var services = new TestPlatformServices
        {
            OnboardingCompleted = true,
            DashboardProfile = TestSnapshots.Dashboard(
                hasSetup: false,
                workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.NoWorkProfile),
            DefaultOperationResult = OperationResult.Success("ProvisioningStarted")
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();

        await viewModel.StartProvisioningCommand.ExecuteAsync(null);

        Assert.Equal(1, services.StartProvisioningCallCount);
        Assert.False(viewModel.StatusIsError);
        Assert.True(viewModel.IsOnboardingVisible);
    }

    [Fact]
    public async Task Unsupported_offline_setup_leaves_online_and_root_commands_available()
    {
        var services = new TestPlatformServices
        {
            SupportsOfflineProvisioning = false,
            OnboardingCompleted = false,
            DashboardProfile = TestSnapshots.Dashboard(hasSetup: false, workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.NoWorkProfile)
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.StartOnboardingCommand.Execute(null);

        Assert.False(viewModel.SupportsOfflineProvisioning);
        Assert.False(viewModel.StartOfflineProvisioningCommand.CanExecute(null));
        await viewModel.StartOfflineProvisioningCommand.ExecuteAsync(null);
        Assert.Equal(0, services.StartOfflineProvisioningCallCount);
        Assert.True(viewModel.StartDirectProvisioningCommand.CanExecute(null));
        Assert.True(viewModel.StartProvisioningCommand.CanExecute(null));
        await viewModel.StartProvisioningCommand.ExecuteAsync(null);
        Assert.Equal(1, services.StartProvisioningCallCount);
    }

    [Fact]
    public async Task StartOfflineProvisioningCommand_requests_offline_profile_creation()
    {
        var services = new TestPlatformServices
        {
            OnboardingCompleted = true,
            DashboardProfile = TestSnapshots.Dashboard(
                hasSetup: false,
                workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.NoWorkProfile),
            DefaultOperationResult = OperationResult.Success("ProvisioningStarted")
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();

        Assert.True(viewModel.SupportsOfflineProvisioning);
        Assert.True(viewModel.StartOfflineProvisioningCommand.CanExecute(null));
        await viewModel.StartOfflineProvisioningCommand.ExecuteAsync(null);

        Assert.Equal(1, services.StartOfflineProvisioningCallCount);
        Assert.Equal(0, services.StartProvisioningCallCount);
        Assert.False(viewModel.StatusIsError);
        Assert.True(viewModel.IsOnboardingVisible);
    }

    [Fact]
    public async Task StartDirectProvisioningCommand_shows_root_denial_and_reenables_creation()
    {
        var services = new TestPlatformServices
        {
            OnboardingCompleted = false,
            DashboardProfile = TestSnapshots.Dashboard(hasSetup: false, workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.NoWorkProfile),
            DefaultOperationResult = OperationResult.Failure("Root-доступ не предоставлен.")
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.StartOnboardingCommand.Execute(null);

        await viewModel.StartDirectProvisioningCommand.ExecuteAsync(null);

        Assert.Equal(1, services.StartDirectProvisioningCallCount);
        Assert.Equal(0, services.StartProvisioningCallCount);
        Assert.Equal(0, services.StartOfflineProvisioningCallCount);
        Assert.True(viewModel.StatusIsError);
        Assert.Equal("Root-доступ не предоставлен.", viewModel.StatusMessage);
        Assert.True(viewModel.HasProvisioningFeedback);
        Assert.True(viewModel.ProvisioningFeedbackIsError);
        Assert.Equal("Root-доступ не предоставлен.", viewModel.ProvisioningFeedback);
        Assert.False(viewModel.IsProvisioningPending);
        Assert.True(viewModel.StartDirectProvisioningCommand.CanExecute(null));
        Assert.True(viewModel.IsOnboardingWorkProfileStep);
        viewModel.OnboardingStep = OnboardingStep.Welcome;
        Assert.False(viewModel.HasProvisioningFeedback);
    }

    [Fact]
    public async Task Provisioning_does_not_report_success_for_failure_without_message()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(hasSetup: false, workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.NoWorkProfile),
            DefaultOperationResult = OperationResult.Failure("")
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.StartOnboardingCommand.Execute(null);

        await viewModel.StartOfflineProvisioningCommand.ExecuteAsync(null);

        Assert.True(viewModel.ProvisioningFeedbackIsError);
        Assert.Equal("GenericOperationFailed", viewModel.ProvisioningFeedback);
    }

    [Fact]
    public async Task Provisioning_shows_error_when_profile_refresh_after_success_fails()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(hasSetup: false, workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.NoWorkProfile),
            DefaultOperationResult = OperationResult.Success("ProvisioningStarted")
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.StartOnboardingCommand.Execute(null);
        services.LoadModulesHandler = _ => throw new InvalidOperationException();

        await viewModel.StartProvisioningCommand.ExecuteAsync(null);

        Assert.True(viewModel.ProvisioningFeedbackIsError);
        Assert.Equal("UpdateState", viewModel.ProvisioningFeedback);
        Assert.False(viewModel.IsProvisioningPending);
    }

    [Fact]
    public async Task StartDirectProvisioningCommand_is_disabled_while_busy_and_after_profile_is_ready()
    {
        var completion = new TaskCompletionSource<OperationResult>();
        var services = new TestPlatformServices
        {
            OnboardingCompleted = false,
            DashboardProfile = TestSnapshots.Dashboard(hasSetup: false, workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.NoWorkProfile),
            DirectProvisioningHandler = () => completion.Task,
            Permissions = TestSnapshots.RequiredOnboardingPermissions(granted: false)
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.StartOnboardingCommand.Execute(null);
        var operation = viewModel.StartDirectProvisioningCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsProvisioningPending);
        Assert.False(viewModel.HasProvisioningFeedback);
        Assert.False(viewModel.StartDirectProvisioningCommand.CanExecute(null));
        Assert.False(viewModel.StartProvisioningCommand.CanExecute(null));
        Assert.False(viewModel.StartOfflineProvisioningCommand.CanExecute(null));
        services.DashboardProfile = TestSnapshots.Dashboard(hasSetup: true, workProfileAvailable: true,
            workProfileState: WorkProfileStateKind.Available);
        completion.SetResult(OperationResult.Success("Рабочий профиль подключен."));
        await operation;
        Assert.False(viewModel.IsProvisioningPending);

        Assert.False(viewModel.StatusIsError);
        Assert.True(viewModel.WorkProfileAvailable);
        Assert.False(viewModel.StartDirectProvisioningCommand.CanExecute(null));
        // Drive the same state check as the monitor without relying on the global Avalonia dispatcher in a unit test.
        await viewModel.CheckOnboardingWorkProfileCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsOnboardingPermissionsStep);
    }

    // Проверяет, что кнопка создания профиля не блокируется stale recovery-состоянием:
    // Android provisioning сам решает, можно ли создать новый профиль после удаления старого.
    [Fact]
    public async Task StartProvisioningCommand_calls_android_when_recovery_was_dismissed()
    {
        var services = new TestPlatformServices
        {
            OnboardingCompleted = true,
            DashboardProfile = TestSnapshots.Dashboard(
                hasSetup: true,
                workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.Unavailable,
                workProfileRecovery: WorkProfileRecoveryKind.DeleteWorkProfile),
            DefaultOperationResult = OperationResult.Success("ProvisioningStarted")
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.WorkProfileRecoveryDismissed = true;

        await viewModel.StartProvisioningCommand.ExecuteAsync(null);

        Assert.Equal(1, services.StartProvisioningCallCount);
        Assert.False(viewModel.StatusIsError);
        Assert.Equal("Updated", viewModel.StatusMessage);
    }

    // Проверяет переход из recovery-окна к настройкам удаления рабочего профиля
    // и перевод Agnosia в режим первой установки.
    [Fact]
    public async Task OpenWorkProfileSettingsCommand_moves_recovery_to_first_setup()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(
                hasSetup: true,
                workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.Unavailable,
                workProfileRecovery: WorkProfileRecoveryKind.DeleteWorkProfile),
            DefaultOperationResult = OperationResult.Success("SettingsOpened")
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();
        await viewModel.OpenWorkProfileSettingsCommand.ExecuteAsync(null);

        Assert.Equal(1, services.OpenWorkProfileSettingsCallCount);
        Assert.False(viewModel.StatusIsError);
        Assert.Equal("SettingsOpened", viewModel.StatusMessage);
        Assert.True(viewModel.IsOnboardingVisible);
        Assert.True(viewModel.IsOnboardingWelcomeStep);
        Assert.Equal("1", viewModel.OnboardingStepLabel);
        Assert.False(viewModel.IsWorkProfileRecoveryVisible);
    }

    // Проверяет, что действие recovery возвращает пользователя в начало онбординга.
    [Fact]
    public async Task RestartOnboardingFromWorkProfileRecoveryCommand_moves_unavailable_work_profile_to_onboarding_start()
    {
        var services = new TestPlatformServices
        {
            OnboardingCompleted = true,
            DashboardProfile = TestSnapshots.Dashboard(
                hasSetup: true,
                workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.Unavailable,
                workProfileRecovery: WorkProfileRecoveryKind.DeleteWorkProfile),
            DefaultOperationResult = OperationResult.Failure("Android blocked provisioning")
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();

        Assert.True(viewModel.IsWorkProfileRecoveryVisible);

        viewModel.RestartOnboardingFromWorkProfileRecoveryCommand.Execute(null);

        Assert.True(viewModel.IsOnboardingVisible);
        Assert.True(viewModel.IsOnboardingWelcomeStep);
        Assert.Equal("1", viewModel.OnboardingStepLabel);
        Assert.False(viewModel.IsWorkProfileRecoveryVisible);
        Assert.Equal(0, services.StartProvisioningCallCount);
    }

    // Проверяет, что на шаге рабочего профиля Agnosia не блокирует Android provisioning своим статусом.
    [Fact]
    public async Task StartProvisioningCommand_calls_android_from_onboarding_when_work_profile_is_unavailable()
    {
        var services = new TestPlatformServices
        {
            OnboardingCompleted = true,
            DashboardProfile = TestSnapshots.Dashboard(
                hasSetup: true,
                workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.Unavailable,
                workProfileRecovery: WorkProfileRecoveryKind.DeleteWorkProfile),
            DefaultOperationResult = OperationResult.Failure("Android blocked provisioning")
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        viewModel.RestartOnboardingFromWorkProfileRecoveryCommand.Execute(null);
        viewModel.StartOnboardingCommand.Execute(null);

        Assert.True(viewModel.CanStartProvisioning);

        await viewModel.StartProvisioningCommand.ExecuteAsync(null);

        Assert.Equal(1, services.StartProvisioningCallCount);
        Assert.True(viewModel.StatusIsError);
        Assert.Equal("Android blocked provisioning", viewModel.StatusMessage);
    }

    // Проверяет переход онбординга с welcome на шаг рабочего профиля.
    [Fact]
    public void StartOnboardingCommand_moves_welcome_step_to_work_profile_step()
    {
        var viewModel = TestWorkspaceFactory.Create();

        viewModel.StartOnboardingCommand.Execute(null);

        Assert.Equal(OnboardingStep.WorkProfile, viewModel.OnboardingStep);
        Assert.True(viewModel.IsOnboardingWorkProfileStep);
        Assert.Equal("2", viewModel.OnboardingStepLabel);
    }

    // Проверяет guard перехода к permissions, пока рабочий профиль недоступен.
    [Fact]
    public async Task ContinueOnboardingToPermissionsCommand_requires_available_work_profile()
    {
        var services = new TestPlatformServices();
        var viewModel = TestWorkspaceFactory.Create(services);
        viewModel.OnboardingStep = OnboardingStep.WorkProfile;
        viewModel.WorkProfileAvailable = false;

        await viewModel.ContinueOnboardingToPermissionsCommand.ExecuteAsync(null);

        Assert.Equal(OnboardingStep.WorkProfile, viewModel.OnboardingStep);
        Assert.Equal(0, services.PermissionLoadCount);
        Assert.True(viewModel.StatusIsError);
        Assert.Equal("CompleteProvisioning", viewModel.StatusMessage);
    }
}
