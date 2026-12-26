using Agnosia.Android.Api.Commands;
using Xunit;

namespace Agnosia.Unit.Android.Commands;

public sealed class ActivityResumeRefreshPolicyTests
{
    [Fact]
    public void Profile_changes_under_quick_settings_are_consumed_once_when_focus_returns()
    {
        var policy = new ActivityResumeRefreshPolicy();
        Assert.False(policy.TryConsumeProfileChange(true, true));
        policy.RecordProfileChange();
        policy.RecordProfileChange();

        Assert.False(policy.TryConsumeProfileChange(true, false));
        Assert.False(policy.TryConsumeProfileChange(false, true));
        Assert.True(policy.TryConsumeProfileChange(true, true));
        Assert.False(policy.TryConsumeProfileChange(true, true));
    }

    [Fact]
    public void Suppressing_an_internal_activity_resume_does_not_drop_a_profile_change()
    {
        var policy = new ActivityResumeRefreshPolicy();
        policy.RecordActivityStart(AgnosiaActions.QueryApps);
        policy.RecordProfileChange();

        Assert.False(policy.ShouldRefreshDashboardOnResume());
        Assert.True(policy.TryConsumeProfileChange(true, true));
    }

    [Theory]
    [InlineData(AgnosiaActions.QueryApps)]
    [InlineData(AgnosiaActions.QueryAppIcon)]
    [InlineData(AgnosiaActions.QueryPermissions)]
    [InlineData(AgnosiaActions.ProfilePing)]
    [InlineData(AgnosiaActions.ConnectCommandProvider)]
    public void Returning_from_internal_read_does_not_refresh_dashboard(string action)
    {
        var policy = new ActivityResumeRefreshPolicy();

        policy.RecordActivityStart(action);

        Assert.False(policy.ShouldRefreshDashboardOnResume());
        Assert.True(policy.ShouldRefreshDashboardOnResume());
    }

    [Theory]
    [InlineData("android.settings.APPLICATION_DETAILS_SETTINGS")]
    [InlineData(AgnosiaActions.RevokeRuntimePermissions)]
    [InlineData(null)]
    public void Returning_from_external_or_mutating_activity_refreshes_dashboard(string? action)
    {
        var policy = new ActivityResumeRefreshPolicy();

        policy.RecordActivityStart(action);

        Assert.True(policy.ShouldRefreshDashboardOnResume());
    }

    [Fact]
    public void Internal_result_without_activity_pause_does_not_suppress_later_resume()
    {
        var policy = new ActivityResumeRefreshPolicy();
        policy.RecordActivityStart(AgnosiaActions.QueryApps);

        policy.RecordActivityResult(activityIsResumed: true);

        Assert.True(policy.ShouldRefreshDashboardOnResume());
    }
}
