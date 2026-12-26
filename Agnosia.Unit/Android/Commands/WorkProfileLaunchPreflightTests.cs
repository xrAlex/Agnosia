using Agnosia.Android.Api.Commands;
using Agnosia.Android.Commands;
using Agnosia.Models;
using Xunit;

namespace Agnosia.Unit.Android.Commands;

public sealed class WorkProfileLaunchPreflightTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Paused_profile_rejects_work_commands_even_if_the_activity_resolves(bool resolvable)
    {
        var profile = new WorkProfileLaunchAvailability(true, true, resolvable);
        Assert.Equal("WorkProfilePaused", profile.PausedProfileError);
        Assert.False(profile.CanSynchronizeSettings);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(null, true)]
    [InlineData(false, false)]
    [InlineData(null, false)]
    public void Without_a_known_pause_the_specific_command_decides_availability(bool? quiet, bool resolvable)
    {
        var profile = new WorkProfileLaunchAvailability(resolvable, quiet, resolvable);
        Assert.Null(profile.PausedProfileError);
        Assert.Equal(resolvable, profile.CanSynchronizeSettings);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, null, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void Launch_plan_distinguishes_temporarily_visible_from_unfrozen(
        bool hidden, bool? awaitingHide, bool expectedIsolation)
    {
        var snapshot = new PackageStateSnapshot(OperationResult.Success("ok"), true, hidden,
            "previous-callback", false, awaitingHide);

        var plan = WorkAppLaunchPlan.FromSnapshot(snapshot);

        Assert.True(plan.Result.Succeeded);
        Assert.Equal(expectedIsolation, plan.Isolated);
        Assert.True(WorkAppLaunchPlan.MatchesCurrentPolicy(!plan.Isolated, hidden, awaitingHide == true));
    }

    [Fact]
    public void Incomplete_or_failed_state_query_cannot_authorize_a_launch()
    {
        var unknown = new PackageStateSnapshot(OperationResult.Success("ok"), true, false, null, false);

        Assert.False(WorkAppLaunchPlan.FromSnapshot(unknown).Result.Succeeded);
        Assert.False(WorkAppLaunchPlan.FromSnapshot(unknown with { Installed = false, AwaitingHide = false }).Result.Succeeded);
        Assert.False(WorkAppLaunchPlan.FromSnapshot(unknown with
            { Result = OperationResult.Failure("offline"), Hidden = true }).Result.Succeeded);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    public void Work_profile_rejects_a_launch_if_isolation_changed_during_dispatch(
        bool direct, bool hidden, bool awaitingHide)
    {
        Assert.False(WorkAppLaunchPlan.MatchesCurrentPolicy(direct, hidden, awaitingHide));
    }

    public static TheoryData<bool, bool?, bool, AndroidAppLaunchIssueKind> BlockedProfiles => new()
    {
        {
            false, false, false,
            AndroidAppLaunchIssueKind.WorkProfileUnavailable
        },
        {
            true, true, true,
            AndroidAppLaunchIssueKind.QuietMode
        },
        {
            true, null, true,
            AndroidAppLaunchIssueKind.WorkProfileUnavailable
        },
        { true, false, false, AndroidAppLaunchIssueKind.WorkProfileUnavailable }
    };

    // Ловит перенос VPN takeover перед проверкой quiet/profile/command target.
    [Theory]
    [MemberData(nameof(BlockedProfiles))]
    public void Evaluate_rejects_unavailable_work_profile_before_launch(
        bool managedProfileExists,
        bool? quietModeEnabled,
        bool commandTargetResolvable,
        AndroidAppLaunchIssueKind expectedIssue)
    {
        var launch = AndroidAppLaunchResult.CommandReceived("com.example.hidden", "Hidden");
        var availability = new WorkProfileLaunchAvailability(
            managedProfileExists,
            quietModeEnabled,
            commandTargetResolvable);

        var failure = WorkProfileLaunchPreflight.Evaluate(launch, availability);

        Assert.NotNull(failure);
        Assert.False(failure.Succeeded);
        Assert.Equal(expectedIssue, failure.Issue);
        Assert.Equal(AndroidAppLaunchStage.CommandReceived, failure.Stage);
    }

    // Ловит fail-open отказ при полностью готовом work-профиле.
    [Fact]
    public void Evaluate_allows_ready_work_profile_with_dpm_command_target()
    {
        var launch = AndroidAppLaunchResult.CommandReceived("com.example.hidden", "Hidden");
        var availability = new WorkProfileLaunchAvailability(
            true,
            false,
            true);

        var failure = WorkProfileLaunchPreflight.Evaluate(launch, availability);

        Assert.Null(failure);
    }
}
