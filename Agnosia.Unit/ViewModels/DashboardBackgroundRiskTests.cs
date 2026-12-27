using System.Collections.Concurrent;
using Agnosia.Models;
using Agnosia.Unit.TestDoubles;
using Agnosia.Unit.TestSupport;
using Xunit;

namespace Agnosia.Unit.ViewModels;

public sealed class DashboardBackgroundRiskTests
{
    private static AppSnapshot App(ProfileKind profile, string package, string revision,
        ApkCheckState state = ApkCheckState.NotChecked) =>
        TestSnapshots.App(profile, package) with
        {
            PrivacyReport = new() { InstallationId = revision, CodeState = state }
        };

    private static AppSnapshot Checked(AppSnapshot app, AppPermissionRiskLevel level = AppPermissionRiskLevel.Dangerous) =>
        app with
        {
            PermissionRiskLevel = level,
            PrivacyReport = app.PrivacyReport! with { CodeState = ApkCheckState.Checked }
        };

    private static Task WaitUntil(Func<bool> condition) =>
        AsyncAssert.EventuallyAsync(condition, "Background risk check should complete.", TimeSpan.FromSeconds(8));

    [Fact]
    public async Task Large_apps_yield_to_other_apps_and_resume_without_a_card()
    {
        var large = App(ProfileKind.Personal, "test.large", "v1");
        var small = App(ProfileKind.Personal, "test.small", "v1");
        var calls = new ConcurrentQueue<string>();
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new([large, small], []),
            Modules = [TestSnapshots.RiskEngineModule()],
            BackgroundRiskHandler = (app, _) =>
            {
                calls.Enqueue(app.PackageName);
                var more = app.PackageName == large.PackageName && app.PrivacyReport?.Coverage is null;
                return Task.FromResult<AppSnapshot?>(Checked(app) with
                {
                    PrivacyReport = app.PrivacyReport! with
                    {
                        CodeState = more ? ApkCheckState.Partial : ApkCheckState.Checked,
                        Coverage = new() { DexFiles = 2, DexRead = more ? 1 : 2, HasMore = more }
                    }
                });
            }
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        await WaitUntil(() => owner.RiskCodeCoverageText == "Основной код проверен у 2 из 2");
        Assert.Equal(["test.large", "test.small", "test.large"], calls.ToArray());
        Assert.Empty(services.AppRiskRequests);
    }

    [Fact]
    public async Task Inventory_checks_both_profiles_without_opening_a_card_and_updates_counts()
    {
        var personal = App(ProfileKind.Personal, "com.example.shared", "personal");
        var work = App(ProfileKind.Work, "com.example.shared", "work");
        var requests = new ConcurrentQueue<(ProfileKind Profile, string Revision)>();
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new([personal], [work]),
            Modules = [TestSnapshots.RiskEngineModule()],
            BackgroundRiskHandler = (app, _) =>
            {
                requests.Enqueue((app.Profile, app.PrivacyReport!.InstallationId));
                return Task.FromResult<AppSnapshot?>(Checked(app));
            }
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        await WaitUntil(() => owner.RiskyAppsCount == 2);

        Assert.False(owner.IsAppControlWindowOpen);
        Assert.Equal([(ProfileKind.Personal, "personal"), (ProfileKind.Work, "work")], requests.ToArray());
        Assert.Empty(services.AppRiskRequests);
    }

    [Fact]
    public async Task Only_unchecked_or_retryable_user_apps_are_checked_and_new_revision_is_checked_on_refresh()
    {
        var checkedApp = App(ProfileKind.Personal, "com.example.checked", "v1", ApkCheckState.Checked);
        var partial = App(ProfileKind.Personal, "com.example.partial", "v1", ApkCheckState.Partial);
        var system = App(ProfileKind.Personal, "com.example.system", "v1") with { IsSystem = true };
        var removed = App(ProfileKind.Personal, "com.example.removed", "v1") with { IsInstalled = false };
        var sentinel = App(ProfileKind.Personal, "com.example.pending", "v1");
        var requests = new ConcurrentQueue<(string Package, string Revision)>();
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new([checkedApp, partial, system, removed, sentinel], []),
            Modules = [TestSnapshots.RiskEngineModule()],
            BackgroundRiskHandler = (app, _) =>
            {
                requests.Enqueue((app.PackageName, app.PrivacyReport!.InstallationId));
                return Task.FromResult<AppSnapshot?>(Checked(app));
            }
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        await WaitUntil(() => owner.RiskyAppsCount == 1);
        Assert.Equal([(sentinel.PackageName, "v1")], requests.ToArray());

        var updated = App(ProfileKind.Personal, checkedApp.PackageName, "v2");
        services.AppInventory = new([updated, partial, system, removed, Checked(sentinel)], []);
        owner.HandlePackageInventoryChanged();
        await WaitUntil(() => requests.Count == 2 && owner.RiskyAppsCount == 2);
        Assert.Equal([(sentinel.PackageName, "v1"), (updated.PackageName, "v2")], requests.ToArray());
    }

    [Fact]
    public async Task Locally_queued_work_check_is_not_duplicated_through_provider()
    {
        var local = App(ProfileKind.Work, "test.local", "v1");
        local = local with { PrivacyReport = local.PrivacyReport! with { CheckingInProfile = true } };
        var remote = App(ProfileKind.Work, "test.next", "v1");
        var requests = new ConcurrentQueue<string>();
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new([], [local, remote]),
            Modules = [TestSnapshots.RiskEngineModule()],
            BackgroundRiskHandler = (app, _) =>
            {
                requests.Enqueue(app.PackageName);
                return Task.FromResult<AppSnapshot?>(Checked(app));
            }
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        await WaitUntil(() => owner.RiskyAppsCount == 1);
        Assert.Equal([remote.PackageName], requests.ToArray());
        Assert.Contains("результаты рабочего профиля", owner.RiskCodeCoverageText);
    }

    [Fact]
    public async Task Disabled_module_does_not_start_background_checks()
    {
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new([App(ProfileKind.Personal, "com.example.pending", "v1")], []),
            Modules = [TestSnapshots.RiskEngineModule(false, AgnosiaModuleState.Disabled)],
            BackgroundRiskHandler = (_, _) =>
            {
                called.TrySetResult();
                return Task.FromResult<AppSnapshot?>(null);
            }
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        await WaitUntil(() => owner.HasCurrentOverviewInventory);
        Assert.NotSame(called.Task, await Task.WhenAny(called.Task, Task.Delay(900, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task Opening_a_card_cancels_background_check_and_late_result_is_ignored()
    {
        var initial = App(ProfileKind.Personal, "com.example.pending", "v1");
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource<AppSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new([initial], []),
            Modules = [TestSnapshots.RiskEngineModule()],
            BackgroundRiskHandler = (_, token) =>
            {
                started.TrySetResult(token);
                return completion.Task;
            }
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);
        owner.OpenAppsSectionCommand.Execute(null);
        await WaitUntil(() => owner.VisibleApps.Count == 1);
        var card = Assert.Single(owner.VisibleApps);
        card.OpenControlsCommand.Execute(null);
        Assert.True(token.IsCancellationRequested);
        completion.SetResult(Checked(initial, AppPermissionRiskLevel.Critical));
        await Task.Delay(180, TestContext.Current.CancellationToken);
        Assert.Equal(AppPermissionRiskLevel.Safe, card.PermissionRiskLevel);
        Assert.Equal(0, owner.CriticalRiskAppsCount);
        card.CloseControlsCommand.Execute(null);
    }

    [Fact]
    public async Task Updating_an_app_cancels_the_old_check_and_keeps_the_new_result()
    {
        var initial = App(ProfileKind.Personal, "com.example.updated", "v1");
        var updated = App(ProfileKind.Personal, initial.PackageName, "v2");
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldResult = new TaskCompletionSource<AppSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new([initial], []),
            Modules = [TestSnapshots.RiskEngineModule()],
            BackgroundRiskHandler = (app, token) =>
            {
                if (app.PrivacyReport!.InstallationId == "v1")
                {
                    started.TrySetResult(token);
                    return oldResult.Task;
                }
                return Task.FromResult<AppSnapshot?>(Checked(app));
            }
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);

        services.AppInventory = new([updated], []);
        await owner.RefreshCommand.ExecuteAsync(null);
        Assert.True(token.IsCancellationRequested);
        await WaitUntil(() => owner.RiskyAppsCount == 1);
        oldResult.SetResult(Checked(initial, AppPermissionRiskLevel.Critical));
        await Task.Delay(180, TestContext.Current.CancellationToken);
        Assert.Equal(0, owner.CriticalRiskAppsCount);
        Assert.Equal(1, owner.RiskyAppsCount);
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("package")]
    [InlineData("revision")]
    [InlineData("system")]
    public async Task Mismatched_result_is_ignored(string mismatch)
    {
        var first = App(ProfileKind.Personal, "com.example.first", "v1");
        var second = App(ProfileKind.Personal, "com.example.second", "v1");
        var reachedSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            AppInventory = new([first, second], []),
            Modules = [TestSnapshots.RiskEngineModule()],
            BackgroundRiskHandler = (app, _) =>
            {
                if (app.PackageName == second.PackageName)
                {
                    reachedSecond.TrySetResult();
                    return Task.FromResult<AppSnapshot?>(Checked(app));
                }
                var result = Checked(app, AppPermissionRiskLevel.Critical);
                result = mismatch switch
                {
                    "profile" => result with { Profile = ProfileKind.Work },
                    "package" => result with { PackageName = "com.example.other" },
                    "revision" => result with { PrivacyReport = result.PrivacyReport! with { InstallationId = "v2" } },
                    "system" => result with { IsSystem = true },
                    _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
                };
                return Task.FromResult<AppSnapshot?>(result);
            }
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        await reachedSecond.Task.WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);
        await WaitUntil(() => owner.RiskyAppsCount == 1);
        Assert.Equal(0, owner.CriticalRiskAppsCount);
    }
}
