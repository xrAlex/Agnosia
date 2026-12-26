using Agnosia.Models;
using Agnosia.Unit.TestDoubles;
using Agnosia.Unit.TestSupport;
using Agnosia.ViewModels;
using Xunit;

namespace Agnosia.Unit.ViewModels;

public sealed class DashboardWorkspaceModuleTests
{
    [Fact]
    public async Task Disabled_risk_module_hides_previously_captured_findings_in_details()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.RiskEngineModule(isEnabled: false, state: AgnosiaModuleState.Disabled)]
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        var app = TestWorkspaceFactory.CreateApp(owner, TestSnapshots.App(ProfileKind.Work) with
        {
            PermissionRiskLevel = AppPermissionRiskLevel.Critical,
            PermissionRiskFindings = [new("CR-LOC-BG-01", AppPermissionRiskLevel.Critical, [])]
        });
        Assert.False(app.ShowRiskSection);
        Assert.Empty(app.RiskReport.Sections);
        Assert.Empty(app.RiskReport.StatusText);
    }
    [Fact]
    public async Task Modules_section_is_available_after_dashboard_setup()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.FileShuttleModule()]
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();
        viewModel.OpenModulesSectionCommand.Execute(null);

        Assert.True(viewModel.CanOpenModulesSection);
        Assert.True(viewModel.IsModulesSectionSelected);
        Assert.Single(viewModel.Modules);
    }

    [Fact]
    public async Task Module_card_opens_details_overlay()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.FileShuttleModule()]
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();
        var module = Assert.Single(viewModel.Modules);
        module.OpenCommand.Execute(null);

        Assert.True(viewModel.IsModuleDetailsOpen);
        Assert.Same(module, viewModel.SelectedModule);
    }

    [Fact]
    public async Task Failed_module_change_explains_the_error_and_clears_it_on_retry()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.LockdownModule(true, AgnosiaModuleState.Unavailable, canSetEnabled: true)],
            DefaultOperationResult = OperationResult.Failure("Рабочий профиль на паузе.")
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        var module = Assert.Single(owner.Modules);
        module.OpenCommand.Execute(null);

        await module.ToggleEnabledCommand.ExecuteAsync(null);

        Assert.True(module.IsEnabled);
        Assert.True(module.HasOperationFeedback);
        Assert.Equal("Рабочий профиль на паузе.", module.OperationFeedback);
        await owner.RefreshCommand.ExecuteAsync(null);
        Assert.True(module.HasOperationFeedback);

        services.SetModuleEnabledHandler = (_, _, _) =>
        {
            services.Modules = [TestSnapshots.LockdownModule()];
            return Task.FromResult(OperationResult.Success("Ok"));
        };
        await module.ToggleEnabledCommand.ExecuteAsync(null);
        Assert.False(module.IsEnabled);
        Assert.False(module.HasOperationFeedback);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Module_failure_has_a_localized_fallback_and_does_not_survive_reopening(bool throws)
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.VpnGuardModule(canSetEnabled: true)],
            SetModuleEnabledHandler = (_, _, _) => throws
                ? throw new InvalidOperationException("internal detail")
                : Task.FromResult(OperationResult.Failure(string.Empty))
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        var module = Assert.Single(owner.Modules);
        module.OpenCommand.Execute(null);
        await module.ToggleEnabledCommand.ExecuteAsync(null);

        Assert.Equal("ModuleUpdateFailed", module.OperationFeedback);
        module.CloseCommand.Execute(null);
        module.OpenCommand.Execute(null);
        Assert.False(module.HasOperationFeedback);
    }

    [Fact]
    public async Task Resuming_the_work_profile_removes_the_obsolete_pause_error_without_closing_the_dialog()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.Unavailable),
            Modules = [TestSnapshots.LockdownModule(true, AgnosiaModuleState.Unavailable, canSetEnabled: true)],
            DefaultOperationResult = OperationResult.Failure("WorkProfilePaused")
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        var module = Assert.Single(owner.Modules);
        module.OpenCommand.Execute(null);
        await module.ToggleEnabledCommand.ExecuteAsync(null);
        Assert.True(module.HasOperationFeedback);

        services.DashboardProfile = TestSnapshots.Dashboard();
        services.Modules = [TestSnapshots.LockdownModule(true, AgnosiaModuleState.Enabled)];
        await owner.RefreshCommand.ExecuteAsync(null);

        Assert.Same(module, owner.SelectedModule);
        Assert.False(module.HasOperationFeedback);
        Assert.True(module.IsEnabled);
    }

    [Fact]
    public async Task A_pause_error_arriving_after_the_profile_resumed_still_reports_the_failed_toggle()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(workProfileAvailable: false,
                workProfileState: WorkProfileStateKind.Unavailable),
            Modules = [TestSnapshots.LockdownModule(true, AgnosiaModuleState.Unavailable, canSetEnabled: true)]
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        var module = Assert.Single(owner.Modules);
        module.OpenCommand.Execute(null);
        services.SetModuleEnabledHandler = (_, _, _) =>
        {
            services.DashboardProfile = TestSnapshots.Dashboard();
            services.Modules = [TestSnapshots.LockdownModule(true, AgnosiaModuleState.Enabled)];
            return Task.FromResult(OperationResult.Failure("WorkProfilePaused"));
        };

        await module.ToggleEnabledCommand.ExecuteAsync(null);

        Assert.True(owner.WorkProfileAvailable);
        Assert.Equal("ModuleUpdateFailed", module.OperationFeedback);
        Assert.True(module.IsEnabled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_late_module_failure_is_scoped_to_the_original_dialog(bool sameModule)
    {
        var result = new TaskCompletionSource<OperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.LockdownModule(canSetEnabled: true), TestSnapshots.FileShuttleModule()],
            SetModuleEnabledHandler = (_, _, _) => result.Task
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        var first = owner.Modules[0];
        first.OpenCommand.Execute(null);
        var change = first.ToggleEnabledCommand.ExecuteAsync(null);
        first.CloseCommand.Execute(null);
        var selected = sameModule ? first : owner.Modules[1];
        selected.OpenCommand.Execute(null);
        result.SetResult(OperationResult.Failure("Previous action failed"));
        await change;

        Assert.Same(selected, owner.SelectedModule);
        Assert.All(owner.Modules, item => Assert.False(item.HasOperationFeedback));
    }

    [Fact]
    public async Task File_shuttle_reports_failed_permission_and_files_requests_in_its_own_dialog()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.FileShuttleModule(requirements:
                [TestSnapshots.ModuleRequirement(PermissionKind.PersonalAllFiles, false)])],
            DefaultOperationResult = OperationResult.Failure("Permission unavailable")
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        var module = Assert.Single(owner.Modules);
        module.OpenCommand.Execute(null);

        await Assert.Single(module.Requirements).RequestCommand.ExecuteAsync(null);
        Assert.Equal("Permission unavailable", module.OperationFeedback);

        services.Modules = [TestSnapshots.FileShuttleModule(true, AgnosiaModuleState.Enabled)];
        await owner.RefreshCommand.ExecuteAsync(null);
        services.DefaultOperationResult = OperationResult.Failure("");
        await module.OpenDocumentsUiCommand.ExecuteAsync(null);
        Assert.Equal("DocumentsUiOpenFailed", module.OperationFeedback);

        services.DefaultOperationResult = OperationResult.Success("Ok");
        await module.OpenDocumentsUiCommand.ExecuteAsync(null);
        Assert.False(module.HasOperationFeedback);
    }

    [Fact]
    public async Task Only_restricted_permission_help_from_the_selected_module_updates_its_feedback()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.VpnGuardModule(requirements:
                [TestSnapshots.ModuleRequirement(PermissionKind.Overlay, false)])],
            DefaultOperationResult = OperationResult.Failure("")
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        var module = Assert.Single(owner.Modules);
        module.OpenCommand.Execute(null);
        var help = Assert.Single(module.Requirements).RestrictedSettingsHelp;

        await help.OpenSettingsCommand.ExecuteAsync(null);
        Assert.Equal("AppDetailsSettingsFailed", module.OperationFeedback);

        services.DefaultOperationResult = OperationResult.Success("Ok");
        var unrelatedHelp = new RestrictedPermissionHelpViewModel(owner, PermissionKind.Overlay, false, true);
        await unrelatedHelp.OpenSettingsCommand.ExecuteAsync(null);
        Assert.Equal("AppDetailsSettingsFailed", module.OperationFeedback);

        await help.OpenSettingsCommand.ExecuteAsync(null);
        Assert.False(module.HasOperationFeedback);
    }

    [Fact]
    public async Task Missing_module_permission_can_request_permission_and_refresh_after_resume()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            DefaultOperationResult = OperationResult.Success("PermissionOpened"),
            Modules =
            [
                TestSnapshots.FileShuttleModule(
                    requirements:
                    [
                        TestSnapshots.ModuleRequirement(PermissionKind.PersonalAllFiles, false)
                    ],
                    canSetEnabled: false)
            ]
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();
        var module = viewModel.Modules.Single();
        module.OpenCommand.Execute(null);
        var requirement = Assert.Single(module.Requirements);

        await requirement.RequestCommand.ExecuteAsync(null);

        Assert.Equal([PermissionKind.PersonalAllFiles], services.PermissionRequests);
        Assert.Equal(1, services.RequestPermissionCallCount);
        var moduleLoadCountBeforeResume = services.ModuleLoadCount;

        viewModel.HandlePrimaryActivityResumed();

        await AsyncAssert.EventuallyAsync(
            () => services.ModuleLoadCount > moduleLoadCountBeforeResume,
            "Module snapshots should reload after returning from all-files settings.");
    }

    [Fact]
    public async Task Module_toggle_does_not_run_when_requirements_are_missing()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules =
            [
                TestSnapshots.FileShuttleModule(
                    requirements:
                    [
                        TestSnapshots.ModuleRequirement(PermissionKind.PersonalAllFiles, false)
                    ],
                    canSetEnabled: false)
            ]
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();
        var module = viewModel.Modules.Single();

        Assert.False(module.ToggleEnabledCommand.CanExecute(null));
        module.ToggleEnabledCommand.Execute(null);

        Assert.Empty(services.SetModuleEnabledRequests);
    }

    [Fact]
    public async Task Module_exposes_requirements_visibility()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.FileShuttleModule(requirements:
                [TestSnapshots.ModuleRequirement(PermissionKind.WorkProfile, true)])]
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();
        var module = viewModel.Modules.Single();

        Assert.False(module.HasRequirements);
        Assert.Empty(module.Requirements);

        module.ApplySnapshot(TestSnapshots.FileShuttleModule(
            requirements:
            [
                TestSnapshots.ModuleRequirement(PermissionKind.WorkProfile, true),
                TestSnapshots.ModuleRequirement(PermissionKind.PersonalAllFiles, false)
            ]));

        Assert.True(module.HasRequirements);
        Assert.Equal(PermissionKind.PersonalAllFiles, Assert.Single(module.Requirements).PermissionKind);
    }

    [Fact]
    public async Task Module_status_tag_is_visible_only_for_non_toggle_states()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.FileShuttleModule()]
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();
        var module = viewModel.Modules.Single();

        Assert.False(module.IsStatusTagVisible);

        module.ApplySnapshot(TestSnapshots.FileShuttleModule(true, AgnosiaModuleState.Enabled));

        Assert.False(module.IsStatusTagVisible);

        module.ApplySnapshot(TestSnapshots.FileShuttleModule(false, AgnosiaModuleState.PartiallyEnabled));

        Assert.True(module.IsStatusTagVisible);
    }

    [Fact]
    public async Task Module_toggle_success_updates_module_state()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.FileShuttleModule(canSetEnabled: true)]
        };
        services.SetModuleEnabledHandler = (module, enabled, _) =>
        {
            services.Modules =
            [
                TestSnapshots.FileShuttleModule(
                    enabled,
                    enabled ? AgnosiaModuleState.Enabled : AgnosiaModuleState.Disabled,
                    canSetEnabled: true)
            ];

            return Task.FromResult(OperationResult.Success(enabled ? "File Shuttle включён." : "File Shuttle выключен."));
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();
        var fileShuttle = viewModel.Modules.Single();

        await fileShuttle.ToggleEnabledCommand.ExecuteAsync(null);

        Assert.Equal([(AgnosiaModuleKind.FileShuttle, true)], services.SetModuleEnabledRequests);
        Assert.False(viewModel.StatusIsError);
        Assert.Equal("File Shuttle включён.", viewModel.StatusMessage);
        Assert.True(viewModel.Modules.Single().IsEnabled);
        Assert.Equal(AgnosiaModuleState.Enabled, viewModel.Modules.Single().State);
    }

    [Fact]
    public async Task Vpn_guard_module_toggle_updates_module_state()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.VpnGuardModule(canSetEnabled: true)]
        };
        services.SetModuleEnabledHandler = (module, enabled, _) =>
        {
            services.Modules =
            [
                TestSnapshots.VpnGuardModule(
                    enabled,
                    enabled ? AgnosiaModuleState.Enabled : AgnosiaModuleState.Disabled,
                    canSetEnabled: true)
            ];

            return Task.FromResult(OperationResult.Success(enabled ? "VPN Guard включён." : "VPN Guard выключен."));
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();
        var vpnGuard = viewModel.Modules.Single();

        await vpnGuard.ToggleEnabledCommand.ExecuteAsync(null);

        Assert.Equal([(AgnosiaModuleKind.VpnGuard, true)], services.SetModuleEnabledRequests);
        Assert.False(viewModel.StatusIsError);
        Assert.Equal("VPN Guard включён.", viewModel.StatusMessage);
        Assert.True(viewModel.Modules.Single().IsEnabled);
        Assert.Equal(AgnosiaModuleState.Enabled, viewModel.Modules.Single().State);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task A_queued_settings_save_keeps_the_local_module_change_even_if_sync_fails(
        bool vpnGuard, bool throws)
    {
        var before = AppSettingsSnapshot.Default with
        {
            DisableVpnBeforeWorkLaunch = vpnGuard,
            EnableVpnAfterWorkFreeze = vpnGuard,
            CrossProfileFileShuttleEnabled = !vpnGuard
        };
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(settings: before),
            Modules = [vpnGuard
                ? TestSnapshots.VpnGuardModule(true, AgnosiaModuleState.Enabled, canSetEnabled: true)
                : TestSnapshots.FileShuttleModule(true, AgnosiaModuleState.Enabled, canSetEnabled: true)]
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        services.SetModuleEnabledHandler = (_, _, _) =>
        {
            viewModel.SelectLightThemeCommand.Execute(null);
            services.DashboardProfile = TestSnapshots.Dashboard(settings: AppSettingsSnapshot.Default);
            services.Modules = [vpnGuard ? TestSnapshots.VpnGuardModule() : TestSnapshots.FileShuttleModule()];
            if (throws) throw new InvalidOperationException("Work profile offline");
            return Task.FromResult(OperationResult.Failure("Work profile offline"));
        };

        await Assert.Single(viewModel.Modules).ToggleEnabledCommand.ExecuteAsync(null);

        Assert.False(Assert.Single(viewModel.Modules).IsEnabled);
        Assert.False(viewModel.DisableVpnBeforeWorkLaunch);
        Assert.True(viewModel.EnableVpnAfterWorkFreeze);
        Assert.False(viewModel.CrossProfileFileShuttleEnabled);
        Assert.Equal(AppSettingsSnapshot.Default with { Theme = AppThemeKind.Light }, Assert.Single(services.SavedSettings));
    }

    [Fact]
    public async Task Lockdown_module_toggle_updates_module_state()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.LockdownModule(canSetEnabled: true)]
        };
        services.SetModuleEnabledHandler = (module, enabled, _) =>
        {
            services.Modules =
            [
                TestSnapshots.LockdownModule(
                    enabled,
                    enabled ? AgnosiaModuleState.Enabled : AgnosiaModuleState.Disabled,
                    canSetEnabled: true)
            ];

            return Task.FromResult(OperationResult.Success(enabled ? "Lockdown включён." : "Lockdown выключен."));
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();
        var lockdown = viewModel.Modules.Single();

        await lockdown.ToggleEnabledCommand.ExecuteAsync(null);

        Assert.Equal([(AgnosiaModuleKind.Lockdown, true)], services.SetModuleEnabledRequests);
        Assert.False(viewModel.StatusIsError);
        Assert.Equal("Lockdown включён.", viewModel.StatusMessage);
        Assert.True(viewModel.Modules.Single().IsEnabled);
        Assert.Equal(AgnosiaModuleState.Enabled, viewModel.Modules.Single().State);
    }

    [Fact]
    public async Task Lockdown_toggle_updates_internet_control_visibility_for_loaded_work_apps()
    {
        var workApp = TestSnapshots.App(ProfileKind.Work);
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new DashboardAppInventorySnapshot([], [workApp]),
            Modules = [TestSnapshots.LockdownModule(canSetEnabled: true)]
        };
        services.SetModuleEnabledHandler = (_, enabled, _) =>
        {
            services.Modules =
            [
                TestSnapshots.LockdownModule(
                    enabled,
                    enabled ? AgnosiaModuleState.Enabled : AgnosiaModuleState.Disabled)
            ];

            return Task.FromResult(OperationResult.Success("Lockdown updated"));
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();
        viewModel.SelectWorkCommand.Execute(null);
        var app = Assert.Single(viewModel.VisibleApps);

        Assert.False(app.ShowInternetAccessControl);

        await viewModel.Modules.Single().ToggleEnabledCommand.ExecuteAsync(null);

        Assert.True(app.ShowInternetAccessControl);
    }

    [Fact]
    public async Task Disabling_lockdown_removes_stale_protection_from_open_risk_report()
    {
        var workApp = TestSnapshots.App(ProfileKind.Work, isInternetBlocked: true);
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new DashboardAppInventorySnapshot([], [workApp]),
            Modules = [TestSnapshots.LockdownModule(true, AgnosiaModuleState.Enabled), TestSnapshots.RiskEngineModule()]
        };
        services.SetModuleEnabledHandler = (_, enabled, _) =>
        {
            services.Modules = [TestSnapshots.LockdownModule(enabled,
                enabled ? AgnosiaModuleState.Enabled : AgnosiaModuleState.Disabled), TestSnapshots.RiskEngineModule()];
            return Task.FromResult(OperationResult.Success("Lockdown updated"));
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        owner.SelectWorkCommand.Execute(null);
        var app = Assert.Single(owner.VisibleApps);
        Assert.NotEmpty(app.RiskReport.ProtectionText);
        var changes = new List<string?>();
        app.PropertyChanged += (_, args) => changes.Add(args.PropertyName);

        await owner.Modules.Single(module => module.Kind == AgnosiaModuleKind.Lockdown)
            .ToggleEnabledCommand.ExecuteAsync(null);

        Assert.False(owner.IsLockdownModuleEnabled);
        Assert.Empty(app.RiskReport.ProtectionText);
        Assert.Contains(nameof(AppItemViewModel.RiskReport), changes);
    }


    [Fact]
    public async Task Risk_engine_module_toggle_updates_module_state()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.RiskEngineModule()]
        };
        services.SetModuleEnabledHandler = (module, enabled, _) =>
        {
            services.Modules =
            [
                TestSnapshots.RiskEngineModule(
                    enabled,
                    enabled ? AgnosiaModuleState.Enabled : AgnosiaModuleState.Disabled)
            ];

            return Task.FromResult(OperationResult.Success(enabled ? "Risk Engine включён." : "Risk Engine выключен."));
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();
        var riskEngine = viewModel.Modules.Single();

        await riskEngine.ToggleEnabledCommand.ExecuteAsync(null);

        Assert.Equal([(AgnosiaModuleKind.RiskEngine, false)], services.SetModuleEnabledRequests);
        Assert.False(viewModel.StatusIsError);
        Assert.Equal("Risk Engine выключен.", viewModel.StatusMessage);
        Assert.False(viewModel.Modules.Single().IsEnabled);
        Assert.Equal(AgnosiaModuleState.Disabled, viewModel.Modules.Single().State);
    }

    [Theory]
    [InlineData(VpnAutomationClientKind.Throne, "Throne")]
    [InlineData(VpnAutomationClientKind.RawlineMobile, "другим приложениям")]
    public async Task Enable_shortcut_setup_hint_follows_the_selected_client_and_restore_setting(
        VpnAutomationClientKind kind, string expected)
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.VpnGuardModule(true, AgnosiaModuleState.Enabled)]
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        var guard = viewModel.Modules.Single();
        guard.OpenCommand.Execute(null);
        Assert.Null(guard.VpnClientSetupHint);
        guard.VpnAfterFreezeClientOptions.Single(o => o.Kind == kind).SelectCommand.Execute(null);
        Assert.Contains(expected, guard.VpnClientSetupHint);
        Assert.False(guard.IsToggleOnlyVpnAfterFreezeWarningVisible);
        Assert.False(guard.IsWgTunnelSettingsVisible);
        viewModel.EnableVpnAfterWorkFreeze = false;
        Assert.Null(guard.VpnClientSetupHint);
    }

    [Fact]
    public async Task Wg_tunnel_settings_survive_switching_clients_without_sharing_the_tunguska_token()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(settings: AppSettingsSnapshot.Default with
            {
                VpnAfterWorkFreezeClient = VpnAutomationClientKind.WgTunnel,
                WgTunnelKey = "wg-key", WgTunnelName = "Home", TunguskaAutomationToken = "other-key"
            }),
            Modules = [TestSnapshots.VpnGuardModule(true, AgnosiaModuleState.Enabled)]
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        var guard = viewModel.Modules.Single();
        guard.OpenCommand.Execute(null);
        Assert.True(guard.IsWgTunnelSettingsVisible);
        Assert.False(guard.IsTunguskaAutomationTokenVisible);
        Assert.Equal("wg-key", guard.WgTunnelKey);
        Assert.Equal("Home", guard.WgTunnelName);
        guard.WgTunnelName = "Work";
        guard.WgTunnelKey = "changed-key";
        guard.VpnAfterFreezeClientOptions.Single(o => o.Kind == VpnAutomationClientKind.Tunguska).SelectCommand.Execute(null);
        Assert.False(guard.IsWgTunnelSettingsVisible);
        Assert.Equal("other-key", guard.TunguskaAutomationToken);
        guard.VpnAfterFreezeClientOptions.Single(o => o.Kind == VpnAutomationClientKind.WgTunnel).SelectCommand.Execute(null);
        Assert.Equal("Work", guard.WgTunnelName);
        Assert.Equal("changed-key", guard.WgTunnelKey);
        viewModel.EnableVpnAfterWorkFreeze = false;
        Assert.False(guard.IsWgTunnelSettingsVisible);
    }

    [Fact]
    public async Task Vpn_guard_module_exposes_vpn_client_settings()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(
                settings: AppSettingsSnapshot.Default with { EnableVpnAfterWorkFreeze = true }),
            Modules = [TestSnapshots.VpnGuardModule(true, AgnosiaModuleState.Enabled)]
        };
        services.SaveSettingsHandler = (settings, _) =>
        {
            services.DashboardProfile = services.DashboardProfile with
            {
                Settings = services.DashboardProfile.Settings with
                {
                    VpnAfterWorkFreezeClient = settings.VpnAfterWorkFreezeClient,
                    TunguskaAutomationToken = settings.TunguskaAutomationToken
                }
            };
            return Task.FromResult(OperationResult.Success("saved"));
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();
        var vpnGuard = viewModel.Modules.Single();
        vpnGuard.OpenCommand.Execute(null);

        Assert.True(vpnGuard.IsVpnGuard);
        Assert.Equal(viewModel.VpnAfterFreezeClientOptions.Count, vpnGuard.VpnAfterFreezeClientOptions.Count);

        vpnGuard.VpnAfterFreezeClientOptions.Single(option => option.Kind == VpnAutomationClientKind.Happ)
            .SelectCommand.Execute(null);

        Assert.True(vpnGuard.IsToggleOnlyVpnAfterFreezeWarningVisible);

        vpnGuard.VpnAfterFreezeClientOptions.Single(option => option.Kind == VpnAutomationClientKind.Tunguska)
            .SelectCommand.Execute(null);
        vpnGuard.TunguskaAutomationToken = "module-token";

        Assert.True(vpnGuard.IsTunguskaAutomationTokenVisible);
        Assert.Equal("module-token", viewModel.TunguskaAutomationToken);
        await vpnGuard.ToggleVpnAutoRestoreCommand.ExecuteAsync(null);
        Assert.False(viewModel.EnableVpnAfterWorkFreeze);
        Assert.False(vpnGuard.IsTunguskaAutomationTokenVisible);
        Assert.True(vpnGuard.IsEnabled);
        Assert.False(services.DashboardProfile.Settings.EnableVpnAfterWorkFreeze);
        await vpnGuard.ToggleVpnAutoRestoreCommand.ExecuteAsync(null);
        Assert.True(vpnGuard.IsTunguskaAutomationTokenVisible);
        Assert.Equal("module-token", vpnGuard.TunguskaAutomationToken);
    }

    [Fact]
    public async Task Confirmed_restore_preference_is_visible_even_when_the_next_dashboard_refresh_fails()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.VpnGuardModule()]
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        var guard = Assert.Single(owner.Modules);
        guard.OpenCommand.Execute(null);
        services.LoadModulesHandler = _ => throw new InvalidOperationException("Work profile offline");

        await guard.ToggleVpnAutoRestoreCommand.ExecuteAsync(null);
        Assert.False(guard.EnableVpnAfterWorkFreeze);
        Assert.False(services.DashboardProfile.Settings.EnableVpnAfterWorkFreeze);
        await guard.ToggleVpnAutoRestoreCommand.ExecuteAsync(null);
        Assert.True(guard.EnableVpnAfterWorkFreeze);
        Assert.True(services.DashboardProfile.Settings.EnableVpnAfterWorkFreeze);
    }

    [Fact]
    public async Task Vpn_restore_toggle_is_serialized_and_shows_failed_local_writes_in_the_module()
    {
        var pending = new TaskCompletionSource<OperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.VpnGuardModule()],
            SetVpnAutoRestoreHandler = _ => pending.Task
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        var guard = Assert.Single(owner.Modules);
        guard.OpenCommand.Execute(null);
        var action = guard.ToggleVpnAutoRestoreCommand.ExecuteAsync(null);
        Assert.False(guard.ToggleVpnAutoRestoreCommand.CanExecute(null));
        pending.SetResult(OperationResult.Failure("Ошибка записи"));
        await action;
        Assert.True(guard.EnableVpnAfterWorkFreeze);
        Assert.Equal("Ошибка записи", guard.OperationFeedback);
        Assert.True(guard.ToggleVpnAutoRestoreCommand.CanExecute(null));
        Assert.Empty(services.SavedSettings);
    }

    [Fact]
    public async Task File_shuttle_requests_a_shortcut_only_for_a_user_action_in_the_enabled_module()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.FileShuttleModule()]
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        var disabled = viewModel.Modules.Single();
        disabled.OpenCommand.Execute(null);
        Assert.False(disabled.PinFileShuttleShortcutCommand.CanExecute(null));
        await disabled.PinFileShuttleShortcutCommand.ExecuteAsync(null);
        disabled.CloseCommand.Execute(null);

        services.Modules = [TestSnapshots.FileShuttleModule(true, AgnosiaModuleState.Enabled)];
        await viewModel.RefreshCommand.ExecuteAsync(null);
        var enabled = viewModel.Modules.Single();
        enabled.OpenCommand.Execute(null);
        Assert.True(enabled.PinFileShuttleShortcutCommand.CanExecute(null));
        await enabled.OpenDocumentsUiCommand.ExecuteAsync(null);
        Assert.Equal(0, services.PinFileShuttleShortcutRequests);

        services.DefaultOperationResult = OperationResult.Failure("Лаунчер не поддерживает ярлыки.");
        await enabled.PinFileShuttleShortcutCommand.ExecuteAsync(null);
        Assert.Equal(1, services.PinFileShuttleShortcutRequests);
        Assert.Equal("Лаунчер не поддерживает ярлыки.", enabled.OperationFeedback);
        Assert.True(enabled.IsEnabled);

        enabled.CloseCommand.Execute(null);
        enabled.OpenCommand.Execute(null);
        Assert.Equal(1, services.PinFileShuttleShortcutRequests);
        services.DefaultOperationResult = OperationResult.Success("Запрос отправлен.");
        await enabled.PinFileShuttleShortcutCommand.ExecuteAsync(null);
        Assert.Equal(2, services.PinFileShuttleShortcutRequests);
        Assert.Equal(1, services.OpenDocumentsUiRequests);
        Assert.False(enabled.HasOperationFeedback);
        Assert.Empty(services.SavedSettings);
    }

    [Fact]
    public async Task Documents_ui_command_is_available_only_when_file_shuttle_is_enabled()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            Modules = [TestSnapshots.FileShuttleModule()]
        };
        var viewModel = TestWorkspaceFactory.Create(services);

        await viewModel.EnsureInitializedAsync();
        var disabledModule = viewModel.Modules.Single();

        Assert.False(disabledModule.OpenDocumentsUiCommand.CanExecute(null));

        services.Modules =
        [
            TestSnapshots.FileShuttleModule(
                true,
                AgnosiaModuleState.Enabled,
                canSetEnabled: true)
        ];

        await viewModel.RefreshCommand.ExecuteAsync(null);
        var enabledModule = viewModel.Modules.Single();

        Assert.True(enabledModule.OpenDocumentsUiCommand.CanExecute(null));

        await enabledModule.OpenDocumentsUiCommand.ExecuteAsync(null);

        Assert.Equal(1, services.OpenDocumentsUiRequests);
    }
}
