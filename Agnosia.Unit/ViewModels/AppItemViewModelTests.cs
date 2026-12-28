using System.Windows.Input;
using Agnosia.Models;
using Agnosia.Unit.TestDoubles;
using Agnosia.Unit.TestSupport;
using Agnosia.ViewModels;
using Xunit;

namespace Agnosia.Unit.ViewModels;

public sealed class AppItemViewModelTests
{
    [Theory]
    [InlineData(ProfileKind.Personal)]
    [InlineData(ProfileKind.Work)]
    public void Catalog_updates_notify_commands_when_their_availability_changes(ProfileKind profile)
    {
        using var app = CreateApp(TestSnapshots.App(profile));
        ICommand[] commands =
        [
            app.CloneCommand, app.MoveToWorkCommand, app.UninstallCommand, app.ToggleFrozenCommand,
            app.ForceFreezeCommand, app.CreateShortcutCommand, app.LaunchCommand,
            app.ToggleInteractionAccessCommand, app.ToggleInternetAccessCommand, app.RevokeRuntimePermissionsCommand
        ];
        var notified = new HashSet<ICommand>();
        foreach (var command in commands)
            command.CanExecuteChanged += (_, _) => notified.Add(command);

        app.ApplySnapshot(app.Snapshot with { IsHidden = true, Label = "Updated", InteractionAllowed = true });
        Assert.Empty(notified);

        void ApplyAndCheck(AppSnapshot snapshot)
        {
            var before = commands.Select(command => command.CanExecute(null)).ToArray();
            notified.Clear();
            app.ApplySnapshot(snapshot);
            for (var i = 0; i < commands.Length; ++i)
                if (before[i] != commands[i].CanExecute(null))
                    Assert.Contains(commands[i], notified);
        }

        ApplyAndCheck(app.Snapshot with { RuntimePermissions = ["android.permission.CAMERA"] });
        ApplyAndCheck(app.Snapshot with { IsSystem = true, CanLaunch = false });
        ApplyAndCheck(app.Snapshot with { IsSystem = false, CanLaunch = true });
        ApplyAndCheck(app.Snapshot with { RuntimePermissions = [] });
    }

    [Fact]
    public async Task Permissions_keep_the_filter_and_use_the_current_snapshot_across_catalog_updates()
    {
        AppSnapshot? requested = null;
        var services = new TestPlatformServices
        {
            LoadAppPermissionsHandler = (snapshot, _) =>
            {
                requested = snapshot;
                return Task.FromResult<IReadOnlyList<AppPermissionSnapshot>>([]);
            }
        };
        using var app = TestWorkspaceFactory.CreateApp(TestWorkspaceFactory.Create(services), TestSnapshots.App(ProfileKind.Work));

        app.ApplySnapshot(app.Snapshot with { Label = "First update" });
        var permissions = app.Permissions;
        permissions.SearchText = "camera";
        await permissions.RefreshCommand.ExecuteAsync(null);
        Assert.Same(app.Snapshot, requested);

        app.ApplySnapshot(app.Snapshot with { Label = "Second update" });
        await app.Permissions.RefreshCommand.ExecuteAsync(null);
        Assert.Same(permissions, app.Permissions);
        Assert.Equal("camera", app.Permissions.SearchText);
        Assert.Same(app.Snapshot, requested);
    }

    [Fact]
    public void Older_inventory_does_not_overwrite_a_more_recent_risk_evaluation()
    {
        var current = TestSnapshots.App(ProfileKind.Personal) with { PermissionRiskEvaluatedAtUtc = DateTimeOffset.UtcNow };
        var app = CreateApp(current);
        app.ApplySnapshot(current with
        {
            IsHidden = true,
            PermissionRiskLevel = AppPermissionRiskLevel.Critical,
            PermissionRiskEvaluatedAtUtc = current.PermissionRiskEvaluatedAtUtc!.Value.AddMinutes(-1)
        });
        Assert.Equal(AppPermissionRiskLevel.Safe, app.PermissionRiskLevel);
        Assert.Equal(current.PermissionRiskEvaluatedAtUtc, app.Snapshot.PermissionRiskEvaluatedAtUtc);
        Assert.True(app.IsHidden);
    }
    [Fact]
    public void Incomplete_checks_invalidate_report_and_show_partial_status()
    {
        var snapshot = TestSnapshots.App(ProfileKind.Personal);
        var app = CreateApp(snapshot);
        var changes = new List<string?>();
        app.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        app.ApplySnapshot(snapshot with { PermissionRiskUnavailableChecks = ["android.permission.SYSTEM_ALERT_WINDOW"] });
        Assert.NotEmpty(app.Snapshot.PermissionRiskUnavailableChecks!);
        Assert.Contains("Не удалось проверить некоторые разрешения", app.RiskReport.StatusText);
        Assert.DoesNotContain("android.permission", app.RiskReport.StatusText);
        Assert.Contains(nameof(app.RiskReport), changes);
        Assert.Empty(app.RiskReport.Summary);
    }
    [Fact]
    public void Low_score_findings_remain_visible_in_details()
    {
        var app = CreateApp(TestSnapshots.App(ProfileKind.Personal) with
        {
            PermissionRiskFindings = [new("SU-MEDIA-PARTIAL-01", AppPermissionRiskLevel.Safe,
                [new("android.permission.READ_MEDIA_VISUAL_USER_SELECTED", AppPermissionRiskEvidenceState.Granted)])]
        });
        Assert.Single(app.RiskReport.Sections);
        Assert.Empty(app.RiskReport.Summary);
    }

    [Fact]
    public void Findings_follow_snapshot_and_show_captured_time()
    {
        var snapshot = TestSnapshots.App(ProfileKind.Personal);
        var app = CreateApp(snapshot);
        var changed = new List<string?>();
        app.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        app.ApplySnapshot(snapshot with
        {
            PermissionRiskLevel = AppPermissionRiskLevel.Critical,
            PermissionRiskFindings = [new("CR-LOC-BG-01", AppPermissionRiskLevel.Critical,
                [new("android.permission.ACCESS_BACKGROUND_LOCATION", AppPermissionRiskEvidenceState.Granted),
                    new("android.permission.INTERNET", AppPermissionRiskEvidenceState.Declared)])],
            PermissionRiskEvaluatedAtUtc = new DateTimeOffset(2026, 9, 26, 11, 32, 0, TimeSpan.Zero)
        });

        Assert.Single(app.RiskReport.Sections);
        Assert.Equal("Местоположение", app.RiskReport.Sections[0].Title);
        Assert.NotEmpty(app.RiskReport.CheckedAtText);
        Assert.Contains(nameof(AppItemViewModel.RiskReport), changed);
    }

    [Fact]
    public void System_app_does_not_show_risk_section()
    {
        var app = CreateApp(TestSnapshots.App(ProfileKind.Personal, isSystem: true));

        Assert.False(app.ShowRiskSection);
        Assert.False(app.ShowRiskSection);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void System_status_change_notifies_the_card_badge(bool wasSystem)
    {
        var snapshot = TestSnapshots.App(ProfileKind.Personal, isSystem: wasSystem);
        var app = CreateApp(snapshot);
        var changed = new List<string?>();
        app.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        app.ApplySnapshot(snapshot with { IsSystem = !wasSystem });

        Assert.Equal(wasSystem ? string.Empty : "System", app.StatusTagLabel);
        Assert.Equal(!wasSystem, app.HasStatusTag);
        Assert.Equal(!wasSystem, app.ShowSecondaryRow);
        Assert.Contains(nameof(AppItemViewModel.StatusTagLabel), changed);
        Assert.Contains(nameof(AppItemViewModel.HasStatusTag), changed);
        Assert.Contains(nameof(AppItemViewModel.ShowSecondaryRow), changed);
    }

    [Theory]
    [InlineData(AppPermissionRiskLevel.Safe)]
    [InlineData(AppPermissionRiskLevel.Dangerous)]
    [InlineData(AppPermissionRiskLevel.Critical)]
    public void Unavailable_analysis_does_not_claim_a_known_risk_level(AppPermissionRiskLevel level)
    {
        var snapshot = TestSnapshots.App(ProfileKind.Work, permissionRiskLevel: level);
        var app = CreateApp(snapshot);
        var changed = new List<string?>();
        app.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        app.ApplySnapshot(snapshot with { PermissionRiskAvailable = false });

        Assert.False(app.IsPermissionRiskSafe);
        Assert.False(app.IsPermissionRiskDangerous);
        Assert.False(app.IsPermissionRiskCritical);
        Assert.Equal("Оценка разрешений недоступна", app.PermissionRiskSummaryText);
        Assert.Empty(app.RiskReport.Sections);
        Assert.Equal("Оценка пока недоступна", app.RiskReport.StatusText);
        Assert.Equal("Оценка разрешений недоступна", app.PermissionRiskTooltip);
        Assert.Contains(nameof(AppItemViewModel.IsPermissionRiskSafe), changed);
        Assert.Contains(nameof(AppItemViewModel.IsPermissionRiskDangerous), changed);
        Assert.Contains(nameof(AppItemViewModel.IsPermissionRiskCritical), changed);
    }

    // Проверяет доступные действия для обычного личного приложения.
    [Fact]
    public void Personal_non_system_app_exposes_move_and_uninstall_controls()
    {
        var app = CreateApp(TestSnapshots.App(ProfileKind.Personal, isSystem: false));

        Assert.Equal("Personal", app.ProfileLabel);
        Assert.True(app.CanClone);
        Assert.True(app.CanMoveToWork);
        Assert.True(app.CanUninstall);
        Assert.False(app.ShowWorkControls);
        Assert.False(app.HasStatusTag);
        Assert.True(app.IsPermissionRiskSafe);
        Assert.False(app.IsPermissionRiskDangerous);
        Assert.False(app.IsPermissionRiskCritical);
        Assert.False(app.ShowPermissionRiskIndicator);
        Assert.False(app.HasRiskyPermissions);
        Assert.Empty(app.RiskReport.Sections);
        Assert.Equal("Признаков повышенного риска не найдено.", app.RiskReport.Summary);
        Assert.Empty(app.RiskyPermissionsText);
        Assert.Equal("Признаков повышенного риска не найдено", app.PermissionRiskTooltip);
        Assert.Equal("Open", app.LaunchLabel);
        Assert.Equal("CopyToWork", app.CloneLabel);
        Assert.Equal("AllowInteraction", app.InteractionLabel);
    }

    [Fact]
    public void Permission_lists_are_available_without_risk_reason()
    {
        var app = CreateApp(TestSnapshots.App(
            ProfileKind.Personal,
            manifestPermissions:
            [
                "android.permission.VIBRATE",
                "android.permission.INTERNET"
            ]));

        Assert.True(app.IsPermissionRiskSafe);
        Assert.False(app.HasRiskyPermissions);
        Assert.True(app.HasPermissionDetails);
        Assert.Equal($"VIBRATE{Environment.NewLine}INTERNET", app.ManifestPermissionsText);
        Assert.False(app.HasRuntimePermissions);
    }

    [Fact]
    public void Revoke_runtime_permissions_is_available_only_for_work_apps_with_runtime_permissions()
    {
        var personal = CreateApp(TestSnapshots.App(
            ProfileKind.Personal,
            runtimePermissions: ["android.permission.CAMERA"]));
        var work = CreateApp(TestSnapshots.App(
            ProfileKind.Work,
            runtimePermissions: ["android.permission.CAMERA"]));
        var workSystem = CreateApp(TestSnapshots.App(
            ProfileKind.Work,
            isSystem: true,
            runtimePermissions: ["android.permission.CAMERA"]));

        Assert.False(personal.CanRevokeRuntimePermissions);
        Assert.True(work.CanRevokeRuntimePermissions);
        Assert.False(workSystem.CanRevokeRuntimePermissions);
    }

    [Fact]
    public void Internet_lockdown_toggle_is_available_only_for_non_system_work_apps()
    {
        var personal = CreateApp(TestSnapshots.App(ProfileKind.Personal));
        var work = CreateApp(TestSnapshots.App(ProfileKind.Work));
        var workSystem = CreateApp(TestSnapshots.App(ProfileKind.Work, isSystem: true));

        Assert.False(personal.CanToggleInternetAccess);
        Assert.True(work.CanToggleInternetAccess);
        Assert.False(workSystem.CanToggleInternetAccess);
        Assert.False(work.ShowInternetAccessControl);
        Assert.Equal("BlockInternet", work.InternetAccessLabel);
    }

    [Fact]
    public void AppItemPresentation_hides_permission_risk_indicator_when_indicator_has_no_value()
    {
        var safeApp = TestSnapshots.App(
            ProfileKind.Personal,
            permissionRiskLevel: AppPermissionRiskLevel.Safe);
        var systemRiskyApp = TestSnapshots.App(
            ProfileKind.Personal,
            isSystem: true,
            permissionRiskLevel: AppPermissionRiskLevel.Critical);
        var unavailableRiskyApp = TestSnapshots.App(
            ProfileKind.Personal,
            permissionRiskAvailable: false,
            permissionRiskLevel: AppPermissionRiskLevel.Critical);
        var riskyUserApp = TestSnapshots.App(
            ProfileKind.Personal,
            permissionRiskLevel: AppPermissionRiskLevel.Dangerous);

        Assert.False(AppItemPresentation.ShouldShowPermissionRiskIndicator(safeApp));
        Assert.False(AppItemPresentation.ShouldShowPermissionRiskIndicator(systemRiskyApp));
        Assert.False(AppItemPresentation.ShouldShowPermissionRiskIndicator(unavailableRiskyApp));
        Assert.True(AppItemPresentation.ShouldShowPermissionRiskIndicator(riskyUserApp));
    }

    // Проверяет, что приложение рабочего профиля не получает межпрофильный обмен по умолчанию.
    [Fact]
    public void Work_app_defaults_interaction_access_to_disabled()
    {
        var app = CreateApp(TestSnapshots.App(ProfileKind.Work));

        Assert.True(app.ShowWorkControls);
        Assert.False(app.InteractionAllowed);
        Assert.Equal("AllowInteraction", app.InteractionLabel);
    }

    // Проверяет состояние скрытого системного приложения в рабочем профиле.
    [Fact]
    public void Work_hidden_system_app_exposes_isolation_state_without_mutating_controls()
    {
        var app = CreateApp(TestSnapshots.App(
            ProfileKind.Work,
            isSystem: true,
            isHidden: true,
            canLaunch: false));

        Assert.Equal("Work", app.ProfileLabel);
        Assert.True(app.ShowWorkControls);
        Assert.False(app.CanFreeze);
        Assert.True(app.IsAgnosiaManaged);
        Assert.True(app.HasStatusTag);
        Assert.True(app.ShowSecondaryRow);
        Assert.False(app.CanClone);
        Assert.False(app.CanUninstall);
        Assert.False(app.ShowPermissionRiskIndicator);
        Assert.False(app.ShowLaunch);
        Assert.Equal("Isolated", app.StatusTagLabel);
        Assert.Equal("UnfreezeAndOpen", app.LaunchLabel);
        Assert.Equal("CopyToPersonal", app.CloneLabel);
    }

    [Fact]
    public void Hidden_work_app_with_front_door_activity_exposes_launch()
    {
        var app = CreateApp(TestSnapshots.App(
            ProfileKind.Work,
            isHidden: true,
            canLaunch: true));

        Assert.True(app.ShowLaunch);
        Assert.True(app.LaunchCommand.CanExecute(null));
    }

    [Fact]
    public void System_app_without_embedded_icon_does_not_request_icon_load()
    {
        var services = new TestPlatformServices();
        var owner = TestWorkspaceFactory.Create(services);
        var personal = TestWorkspaceFactory.CreateApp(
            owner,
            TestSnapshots.App(ProfileKind.Personal, isSystem: true));
        var work = TestWorkspaceFactory.CreateApp(
            owner,
            TestSnapshots.App(ProfileKind.Work, isSystem: true));

        Assert.False(personal.HasIcon);
        Assert.False(work.HasIcon);

        Assert.Empty(services.AppIconLoadRequests);
    }

    // Проверяет отображаемое состояние рейтинга разрешений.
    [Fact]
    public void Permission_risk_properties_reflect_snapshot_rating()
    {
        var app = CreateApp(TestSnapshots.App(
            ProfileKind.Personal,
            permissionRiskLevel: AppPermissionRiskLevel.Critical,
            riskyPermissions:
            [
                "android.permission.CAMERA",
                "android.permission.RECORD_AUDIO"
            ]));

        Assert.Equal(AppPermissionRiskLevel.Critical, app.PermissionRiskLevel);
        Assert.False(app.IsPermissionRiskSafe);
        Assert.False(app.IsPermissionRiskDangerous);
        Assert.True(app.IsPermissionRiskCritical);
        Assert.True(app.HasRiskyPermissions);
        Assert.Equal("CAMERA, RECORD_AUDIO", app.RiskyPermissionsText);
        Assert.Equal("Критический риск", app.PermissionRiskTooltip);
        Assert.Equal("Критический риск", app.PermissionRiskSummaryText);
        Assert.Contains("может использовать камеру", app.PermissionRiskReasons);
        Assert.Contains("может использовать микрофон", app.PermissionRiskReasons);
    }

    [Theory]
    [InlineData(ProfileKind.Personal)]
    [InlineData(ProfileKind.Work)]
    public void Dangerous_permission_explanations_are_visible_in_app_details(ProfileKind profile)
    {
        var app = CreateApp(TestSnapshots.App(
            profile,
            permissionRiskLevel: AppPermissionRiskLevel.Dangerous,
            riskyPermissions: ["android.permission.CAMERA"]));

        Assert.True(app.HasPermissionRiskReasons);
        Assert.True(app.ShowPermissionRiskReasons);
        Assert.Contains("может использовать камеру", app.PermissionRiskReasons);
    }

    [Fact]
    public void Permission_risk_indicator_is_hidden_when_risk_engine_is_unavailable()
    {
        var app = CreateApp(TestSnapshots.App(
            ProfileKind.Personal,
            permissionRiskAvailable: false));

        Assert.False(app.IsPermissionRiskSafe);
        Assert.False(app.ShowPermissionRiskIndicator);
    }

    [Fact]
    public void Risk_reasons_do_not_infer_camera_or_internet_access_from_other_signals()
    {
        var app = CreateApp(TestSnapshots.App(ProfileKind.Personal,
            permissionRiskLevel: AppPermissionRiskLevel.Dangerous,
            riskyPermissions: ["android.permission.FOREGROUND_SERVICE_CAMERA", "android.permission.BLUETOOTH_CONNECT"],
            permissionRiskScoreBreakdown: new AppPermissionRiskScoreBreakdown(0, 0, 1, 0, 0, 0, 0)));
        Assert.Equal(["запрашивает разрешение продолжать съёмку в фоне",
            "может обмениваться данными с подключёнными устройствами Bluetooth"], app.PermissionRiskReasons);
    }

    [Fact]
    public void Permission_risk_details_are_composed_from_snapshot_evidence()
    {
        var app = CreateApp(TestSnapshots.App(
            ProfileKind.Personal,
            permissionRiskLevel: AppPermissionRiskLevel.Dangerous,
            riskyPermissions:
            [
                "android.permission.READ_SMS",
                "android.permission.INTERNET"
            ],
            matchedPermissionRiskRuleIds:
            [
                "SU-SMS-READ-01",
                "SU-SMS-READ-NET-01"
            ],
            permissionRiskScoreBreakdown: new AppPermissionRiskScoreBreakdown(
                DataSensitivityScore: 4,
                PersistenceScore: 0,
                ExfiltrationScore: 2,
                ControlSurfaceScore: 0,
                StealthScore: 0,
                LegitimacyPenalty: 0,
                ConfidenceScore: 1),
            manifestPermissions:
            [
                "android.permission.READ_SMS",
                "android.permission.INTERNET"
            ],
            runtimePermissions:
            [
                "android.permission.READ_SMS"
            ]));

        Assert.Equal("Повышенный риск", app.PermissionRiskSummaryText);
        Assert.Contains("может читать сохранённые SMS", app.PermissionRiskReasons);
        Assert.DoesNotContain(app.PermissionRiskReasons, reason => reason.Contains("отправлять SMS"));
        Assert.Contains("имеет доступ в интернет", app.PermissionRiskReasons);
        Assert.True(app.HasPermissionDetails);
        Assert.True(app.HasManifestPermissions);
        Assert.True(app.HasRuntimePermissions);
        Assert.Equal($"READ_SMS{Environment.NewLine}INTERNET", app.ManifestPermissionsText);
        Assert.Equal("READ_SMS", app.RuntimePermissionsText);
    }

    // Проверяет обновление вычисляемых свойств и PropertyChanged при новом snapshot.
    [Fact]
    public void ApplySnapshot_updates_derived_properties_and_raises_change_notifications()
    {
        var app = CreateApp(TestSnapshots.App(ProfileKind.Personal, label: "Alpha", interactionAllowed: true));
        var changedProperties = new List<string?>();
        app.PropertyChanged += (_, args) => changedProperties.Add(args.PropertyName);

        app.ApplySnapshot(TestSnapshots.App(
            ProfileKind.Personal,
            label: "Beta",
            isSystem: true,
            canLaunch: false,
            isInstalled: false,
            interactionAllowed: false,
            isInternetBlocked: true,
            permissionRiskLevel: AppPermissionRiskLevel.Dangerous,
            riskyPermissions: ["android.permission.INTERNET"]));

        Assert.Equal("Beta", app.Label);
        Assert.Equal("B", app.Monogram);
        Assert.True(app.CanClone);
        Assert.False(app.CanMoveToWork);
        Assert.False(app.CanUninstall);
        Assert.False(app.ShowLaunch);
        Assert.Equal("NotInstalled", app.StatusTagLabel);
        Assert.Equal("AllowInteraction", app.InteractionLabel);
        Assert.True(app.IsInternetBlocked);
        Assert.Equal("UnblockInternet", app.InternetAccessLabel);
        Assert.Equal(AppPermissionRiskLevel.Dangerous, app.PermissionRiskLevel);
        Assert.True(app.IsPermissionRiskDangerous);
        Assert.True(app.HasRiskyPermissions);
        Assert.Equal("INTERNET", app.RiskyPermissionsText);
        Assert.Contains(nameof(AppItemViewModel.Label), changedProperties);
        Assert.Contains(nameof(AppItemViewModel.Monogram), changedProperties);
        Assert.Contains(nameof(AppItemViewModel.CanMoveToWork), changedProperties);
        Assert.Contains(nameof(AppItemViewModel.CanUninstall), changedProperties);
        Assert.Contains(nameof(AppItemViewModel.CanFreeze), changedProperties);
        Assert.Contains(nameof(AppItemViewModel.ShowPermissionRiskIndicator), changedProperties);
        Assert.Contains(nameof(AppItemViewModel.ShowLaunch), changedProperties);
        Assert.Contains(nameof(AppItemViewModel.StatusTagLabel), changedProperties);
        Assert.Contains(nameof(AppItemViewModel.InteractionLabel), changedProperties);
        Assert.Contains(nameof(AppItemViewModel.IsInternetBlocked), changedProperties);
        Assert.Contains(nameof(AppItemViewModel.InternetAccessLabel), changedProperties);
        Assert.Contains(nameof(AppItemViewModel.PermissionRiskLevel), changedProperties);
        Assert.Contains(nameof(AppItemViewModel.IsPermissionRiskDangerous), changedProperties);
        Assert.Contains(nameof(AppItemViewModel.PermissionRiskTooltip), changedProperties);
        Assert.Contains(nameof(AppItemViewModel.PermissionRiskSummaryText), changedProperties);
        Assert.Contains(nameof(AppItemViewModel.PermissionRiskReasons), changedProperties);
        Assert.Contains(nameof(AppItemViewModel.HasPermissionRiskReasons), changedProperties);
        Assert.Contains(nameof(AppItemViewModel.HasRiskyPermissions), changedProperties);
        Assert.Contains(nameof(AppItemViewModel.RiskyPermissionsText), changedProperties);
    }

    // Проверяет запрет смены идентичности app item через ApplySnapshot.
    [Fact]
    public void ApplySnapshot_rejects_identity_changes()
    {
        var app = CreateApp(TestSnapshots.App(ProfileKind.Personal, packageName: "com.example.alpha"));

        var exception = Assert.Throws<InvalidOperationException>(() =>
            app.ApplySnapshot(TestSnapshots.App(ProfileKind.Personal, packageName: "com.example.beta")));

        Assert.Equal("App item identity cannot be changed.", exception.Message);
    }

    private static AppItemViewModel CreateApp(AppSnapshot snapshot)
    {
        return TestWorkspaceFactory.CreateApp(TestWorkspaceFactory.Create(), snapshot);
    }
}
