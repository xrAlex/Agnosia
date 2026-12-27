using Agnosia.Android.Commands;
using Agnosia.Models;
using Xunit;

namespace Agnosia.Unit.Android.Commands;

public sealed class AndroidCommandRouterTests
{
    [Fact]
    public void App_permission_query_uses_work_provider_with_activity_fallback()
    {
        var envelope = CreateEnvelope(AndroidCommandKind.QueryAppPermissions,
            AndroidCommandTargetProfile.Work, AndroidCommandInteractivity.NonInteractive,
            AndroidCommandPriority.UserBlocking);
        Assert.Equal([AndroidCommandTransportKind.Provider, AndroidCommandTransportKind.Activity],
            AndroidCommandRouter.GetRoute(envelope, providerEnabled: true).Transports);
    }

    [Fact]
    public void App_risk_query_uses_work_provider_with_activity_fallback()
    {
        var envelope = CreateEnvelope(AndroidCommandKind.QueryAppRisk,
            AndroidCommandTargetProfile.Work, AndroidCommandInteractivity.NonInteractive,
            AndroidCommandPriority.Background);
        Assert.Equal([AndroidCommandTransportKind.Provider, AndroidCommandTransportKind.Activity],
            AndroidCommandRouter.GetRoute(envelope, providerEnabled: true).Transports);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Provider_only_risk_requests_never_fall_back_to_activity(bool enabled)
    {
        var envelope = CreateEnvelope(AndroidCommandKind.QueryAppRisk,
            AndroidCommandTargetProfile.Work, AndroidCommandInteractivity.NonInteractive,
            AndroidCommandPriority.Background) with { ProviderOnly = true };
        Assert.Equal([AndroidCommandTransportKind.Provider],
            AndroidCommandRouter.GetRoute(envelope, providerEnabled: enabled).Transports);
        Assert.Equal([AndroidCommandTransportKind.Provider],
            AndroidCommandRouter.GetRoute(envelope, providerEnabled: enabled,
                preference: CommandTransportPreference.Activity).Transports);
    }

    [Fact]
    public void GetRoute_PackageStateQuery_UsesActivityTransport()
    {
        var envelope = CreateEnvelope(
            AndroidCommandKind.QueryPackageState,
            AndroidCommandTargetProfile.Work,
            AndroidCommandInteractivity.NonInteractive,
            AndroidCommandPriority.UserBlocking);

        var route = AndroidCommandRouter.GetRoute(envelope);

        Assert.Equal([AndroidCommandTransportKind.Activity], route.Transports);
    }

    [Fact]
    public void GetRoute_NonInteractiveWorkCommand_UsesActivityTransport()
    {
        var envelope = CreateEnvelope(
            AndroidCommandKind.QueryApps,
            AndroidCommandTargetProfile.Work,
            AndroidCommandInteractivity.NonInteractive,
            AndroidCommandPriority.Refresh);

        var route = AndroidCommandRouter.GetRoute(envelope);

        Assert.Equal([AndroidCommandTransportKind.Activity], route.Transports);
    }

    [Fact]
    public void GetRoute_NonInteractivePersonalCommand_UsesDirectLocalTransport()
    {
        var envelope = CreateEnvelope(
            AndroidCommandKind.QueryLogs,
            AndroidCommandTargetProfile.Personal,
            AndroidCommandInteractivity.NonInteractive,
            AndroidCommandPriority.Refresh);

        var route = AndroidCommandRouter.GetRoute(envelope);

        Assert.Equal([AndroidCommandTransportKind.DirectLocal], route.Transports);
    }

    // WorkAppFrozen доставляется отдельным подписанным PendingIntent, а не command transport.
    [Fact]
    public void GetRoute_InteractiveWorkCommand_UsesActivityOnly()
    {
        var envelope = CreateEnvelope(
            AndroidCommandKind.RequestUsageStatsAccess,
            AndroidCommandTargetProfile.Work,
            AndroidCommandInteractivity.Interactive,
            AndroidCommandPriority.UserBlocking);

        var route = AndroidCommandRouter.GetRoute(envelope);

        Assert.Equal([AndroidCommandTransportKind.Activity], route.Transports);
    }

    private static AndroidCommandEnvelope CreateEnvelope(
        AndroidCommandKind kind,
        AndroidCommandTargetProfile targetProfile,
        AndroidCommandInteractivity interactivity,
        AndroidCommandPriority priority)
    {
        return new AndroidCommandEnvelope(
            Guid.NewGuid(),
            kind,
            targetProfile,
            interactivity,
            priority,
            TimeSpan.FromSeconds(30),
            null);
    }
}
