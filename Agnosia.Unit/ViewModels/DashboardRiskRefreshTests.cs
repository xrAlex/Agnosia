using Agnosia.Models;
using Agnosia.Unit.TestDoubles;
using Agnosia.Unit.TestSupport;
using Xunit;

namespace Agnosia.Unit.ViewModels;

public sealed class DashboardRiskRefreshTests
{
    [Fact]
    public void Collapsed_report_does_not_materialize_section_controls_when_cache_changes()
    {
        var app = TestWorkspaceFactory.CreateApp(TestWorkspaceFactory.Create(new TestPlatformServices()),
            TestSnapshots.App(ProfileKind.Personal) with
            {
                PrivacyReport = new() { Signals = [PrivacySignal.DynamicCode] }
            });
        Assert.Empty(app.ExpandedRiskSections);
        app.IsRiskReportExpanded = true;
        Assert.NotEmpty(app.ExpandedRiskSections);
        app.ApplySnapshot(app.Snapshot with { PrivacyReport = new() });
        Assert.Empty(app.ExpandedRiskSections);
    }

    [Fact]
    public void Optional_checks_stay_collapsed_until_requested_and_close_with_the_report()
    {
        var app = TestWorkspaceFactory.CreateApp(TestWorkspaceFactory.Create(new TestPlatformServices()),
            TestSnapshots.App(ProfileKind.Personal) with { PrivacyReport = new() { Signals = [PrivacySignal.ClipboardRead] } });
        app.IsRiskReportExpanded = true;
        Assert.Empty(app.ExpandedAdditionalChecks);
        app.IsAdditionalRiskInfoExpanded = true;
        Assert.Single(app.ExpandedAdditionalChecks);
        app.IsRiskReportExpanded = false;
        Assert.False(app.IsAdditionalRiskInfoExpanded);
        Assert.Empty(app.ExpandedAdditionalChecks);
    }

    [Fact]
    public void Opening_a_card_loads_summary_before_code_and_preserves_card_state()
    {
        var initial = TestSnapshots.App(ProfileKind.Work) with
        {
            PrivacyReport = new() { InstallationId = "v1", CodeState = ApkCheckState.NotChecked }
        };
        var summary = initial with { PermissionRiskLevel = AppPermissionRiskLevel.Dangerous };
        var detailed = summary with
        {
            PrivacyReport = summary.PrivacyReport! with { CodeState = ApkCheckState.Checked }
        };
        var services = new TestPlatformServices
        {
            LoadAppRiskHandler = (_, code, _) => Task.FromResult<AppSnapshot?>(code ? detailed : summary)
        };
        var owner = TestWorkspaceFactory.Create(services);
        var app = TestWorkspaceFactory.CreateApp(owner, initial);

        app.OpenControlsCommand.Execute(null);

        Assert.Same(app, owner.SelectedApp);
        Assert.Equal(AppPermissionRiskLevel.Dangerous, app.PermissionRiskLevel);
        Assert.Equal(ApkCheckState.Checked, app.Snapshot.PrivacyReport!.CodeState);
        Assert.Equal([(initial.PackageName, false), (initial.PackageName, true)], services.AppRiskRequests);
    }

    [Fact]
    public async Task Opening_a_large_app_continues_the_cached_slice_and_stops_when_finished()
    {
        var initial = TestSnapshots.App(ProfileKind.Personal) with
        {
            PrivacyReport = new() { InstallationId = "v1", CodeState = ApkCheckState.Partial,
                Coverage = new() { DexFiles = 3, DexRead = 1, HasMore = true } }
        };
        var services = new TestPlatformServices
        {
            LoadAppRiskHandler = (current, code, _) =>
            {
                if (!code) return Task.FromResult<AppSnapshot?>(initial);
                var progress = current.PrivacyReport!.Coverage!;
                var count = progress.DexRead + 1;
                return Task.FromResult<AppSnapshot?>(current with
                {
                    PrivacyReport = current.PrivacyReport with
                    {
                        CodeState = count == 3 ? ApkCheckState.Checked : ApkCheckState.Partial,
                        Coverage = progress with { DexRead = count, HasMore = count < 3 }
                    }
                });
            }
        };
        var owner = TestWorkspaceFactory.Create(services);
        var app = TestWorkspaceFactory.CreateApp(owner, initial);
        app.OpenControlsCommand.Execute(null);
        await AsyncAssert.EventuallyAsync(() => app.Snapshot.PrivacyReport?.CodeState == ApkCheckState.Checked,
            "All pending slices should complete while the card stays open.");
        Assert.Equal([false, true, true], services.AppRiskRequests.Select(r => r.Item2));
    }

    [Fact]
    public void System_apps_do_not_start_risk_checks()
    {
        var services = new TestPlatformServices();
        var owner = TestWorkspaceFactory.Create(services);
        var app = TestWorkspaceFactory.CreateApp(owner, isSystem: true);

        app.OpenControlsCommand.Execute(null);

        Assert.False(app.ShowRiskSection);
        Assert.Empty(services.AppRiskRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_response_cannot_update_card_after_close_or_replacement(bool replace)
    {
        var initial = TestSnapshots.App(ProfileKind.Personal) with
        {
            PrivacyReport = new() { InstallationId = "v1", CodeState = ApkCheckState.Checked }
        };
        var services = new TestPlatformServices();
        var owner = TestWorkspaceFactory.Create(services);
        var app = TestWorkspaceFactory.CreateApp(owner, initial);
        app.OpenControlsCommand.Execute(null);
        var completion = new TaskCompletionSource<AppSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token = default;
        services.LoadAppRiskHandler = (_, _, cancellation) =>
        {
            token = cancellation;
            return completion.Task;
        };
        var pending = app.RefreshRiskAsync();

        if (replace)
        {
            services.LoadAppRiskHandler = null;
            TestWorkspaceFactory.CreateApp(owner, packageName: "com.example.other").OpenControlsCommand.Execute(null);
        }
        else app.CloseControlsCommand.Execute(null);

        Assert.True(token.IsCancellationRequested);
        completion.SetResult(initial with { PermissionRiskLevel = AppPermissionRiskLevel.Critical });
        await pending;
        Assert.Equal(initial.PermissionRiskLevel, app.PermissionRiskLevel);
        Assert.False(app.IsRiskRefreshing);
    }

    [Fact]
    public async Task Checked_code_in_cached_report_does_not_request_a_second_scan()
    {
        var snapshot = TestSnapshots.App(ProfileKind.Personal) with
        {
            PrivacyReport = new() { InstallationId = "cached", CodeState = ApkCheckState.Checked }
        };
        var services = new TestPlatformServices();
        var owner = TestWorkspaceFactory.Create(services);
        var app = TestWorkspaceFactory.CreateApp(owner, snapshot);

        await app.RefreshRiskAsync();

        Assert.Equal([(snapshot.PackageName, false)], services.AppRiskRequests);
        Assert.Equal("cached", app.Snapshot.PrivacyReport!.InstallationId);
    }

    [Fact]
    public void Older_inventory_cannot_replace_newer_risk_evidence()
    {
        var now = DateTimeOffset.UtcNow;
        var snapshot = TestSnapshots.App(ProfileKind.Personal) with
        {
            PermissionRiskLevel = AppPermissionRiskLevel.Critical,
            PermissionRiskEvaluatedAtUtc = now,
            PrivacyReport = new() { InstallationId = "v1", CodeState = ApkCheckState.Checked }
        };
        var app = TestWorkspaceFactory.CreateApp(TestWorkspaceFactory.Create(new TestPlatformServices()), snapshot);
        app.ApplySnapshot(snapshot with
        {
            Label = "Updated label",
            PermissionRiskLevel = AppPermissionRiskLevel.Safe,
            PermissionRiskEvaluatedAtUtc = now.AddMinutes(-1),
            PrivacyReport = null
        });

        Assert.Equal("Updated label", app.Snapshot.Label);
        Assert.Equal(AppPermissionRiskLevel.Critical, app.PermissionRiskLevel);
        Assert.Equal("v1", app.Snapshot.PrivacyReport!.InstallationId);
    }
}
