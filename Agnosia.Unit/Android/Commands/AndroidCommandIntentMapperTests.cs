using Agnosia.Android.Api.Commands;
using Agnosia.Android.Commands;
using Xunit;

namespace Agnosia.Unit.Android.Commands;

public sealed class AndroidCommandIntentMapperTests
{
    public static TheoryData<string, string> RequiredActionMappings => new()
    {
        { nameof(AndroidCommandKind.ProfilePing), AgnosiaActions.ProfilePing },
        { nameof(AndroidCommandKind.QueryApps), AgnosiaActions.QueryApps },
        { nameof(AndroidCommandKind.QueryWidgetApps), AgnosiaActions.QueryWidgetApps },
        { nameof(AndroidCommandKind.QueryAppIcon), AgnosiaActions.QueryAppIcon },
        { nameof(AndroidCommandKind.QueryAppIcons), AgnosiaActions.QueryAppIcons },
        { nameof(AndroidCommandKind.QueryLogs), AgnosiaActions.QueryLogs },
        { nameof(AndroidCommandKind.QueryCrossProfilePackages), AgnosiaActions.QueryCrossProfilePackages },
        { nameof(AndroidCommandKind.QueryPermissions), AgnosiaActions.QueryPermissions },
        { nameof(AndroidCommandKind.QueryUsageStatsAccess), AgnosiaActions.QueryUsageStatsAccess },
        { nameof(AndroidCommandKind.QueryPackageInstallAccess), AgnosiaActions.QueryPackageInstallAccess },
        { nameof(AndroidCommandKind.ConfigureWorkKeyboard), "agnosia.action.CONFIGURE_WORK_KEYBOARD" },
        { nameof(AndroidCommandKind.QueryAllFilesAccess), AgnosiaActions.QueryAllFilesAccess },
        { nameof(AndroidCommandKind.QueryPackageState), "agnosia.action.QUERY_PACKAGE_STATE" },
        { nameof(AndroidCommandKind.FreezeIsolatedApps), AgnosiaActions.FreezeIsolatedApps },
        { nameof(AndroidCommandKind.QueryAppPermissions), AgnosiaActions.QueryAppPermissions },
        { nameof(AndroidCommandKind.QueryAppRisk), AgnosiaActions.QueryAppRisk }
    };

    [Theory]
    [MemberData(nameof(RequiredActionMappings))]
    public void ToAction_MapsRequiredCommandKinds(string kindName, string expectedAction)
    {
        var kind = Enum.Parse<AndroidCommandKind>(kindName);

        var action = AndroidCommandIntentMapper.ToAction(kind);

        Assert.Equal(expectedAction, action);
    }

    [Fact]
    public void ToAction_MapsEveryActivityCommandKindToTargetProfileActivityAction()
    {
        var targetProfileActions = AgnosiaActions.TargetProfileActivityActions.ToHashSet(StringComparer.Ordinal);

        foreach (var kind in Enum.GetValues<AndroidCommandKind>())
        {
            var action = AndroidCommandIntentMapper.ToAction(kind);

            Assert.Contains(action, targetProfileActions);
        }
    }

    [Fact]
    public void TryFromAction_RoundTripsEveryActivityCommandKind()
    {
        foreach (var kind in Enum.GetValues<AndroidCommandKind>())
        {
            var action = AndroidCommandIntentMapper.ToAction(kind);

            Assert.True(AndroidCommandIntentMapper.TryFromAction(action, out var actual));
            Assert.Equal(kind, actual);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("agnosia.action.UNKNOWN")]
    [InlineData(AgnosiaActions.WorkAppFrozen)]
    public void TryFromAction_RejectsUnknownActions(string? action)
    {
        Assert.False(AndroidCommandIntentMapper.TryFromAction(action, out _));
    }
}
