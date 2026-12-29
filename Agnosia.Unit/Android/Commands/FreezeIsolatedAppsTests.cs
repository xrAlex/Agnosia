using Agnosia.Android.Commands;
using Agnosia.Android.Commands.Handlers;
using Agnosia.Models;
using Xunit;

namespace Agnosia.Unit.Android.Commands;

public sealed class FreezeIsolatedAppsTests
{
    [Fact]
    public void A_bulk_freeze_can_only_fall_back_before_dispatch()
    {
        const AndroidCommandKind kind = AndroidCommandKind.FreezeIsolatedApps;
        Assert.True(ProviderCommandPolicy.Supports(kind));
        Assert.True(ProviderCommandPolicy.IsMutation(kind));
        Assert.True(ProviderCommandPolicy.CanFallbackToActivity(kind, "grant_missing"));
        Assert.False(ProviderCommandPolicy.CanFallbackToActivity(kind, "outcome_unknown"));
        Assert.False(ProviderCommandPolicy.CanFallbackToActivity(kind, "provider_timeout"));
        Assert.False(ProviderCommandPolicy.CanFallbackToActivity(kind, null));
    }

    [Fact]
    public void Only_foreground_widget_queries_can_use_activity_transport()
    {
        var query = new AndroidCommandEnvelope(Guid.NewGuid(), AndroidCommandKind.QueryWidgetApps,
            AndroidCommandTargetProfile.Work, AndroidCommandInteractivity.NonInteractive,
            AndroidCommandPriority.Background, TimeSpan.FromSeconds(7), null);
        Assert.True(ProviderCommandPolicy.Supports(query.Kind));
        Assert.False(ProviderCommandPolicy.IsMutation(query.Kind));
        Assert.Equal([AndroidCommandTransportKind.Provider], AndroidCommandRouter.GetRoute(
            query with { ProviderOnly = true }, true, CommandTransportPreference.Activity).Transports);
        Assert.Equal([AndroidCommandTransportKind.Activity], AndroidCommandRouter.GetRoute(
            query, false, CommandTransportPreference.Activity).Transports);
        Assert.Equal([AndroidCommandTransportKind.Provider, AndroidCommandTransportKind.Activity],
            AndroidCommandRouter.GetRoute(query, true).Transports);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{ }")]
    public void Empty_requests_are_accepted(string? payload) =>
        Assert.True(FreezeIsolatedAppsCommandHandler.IsEmptyRequest(payload));

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{\"package\":\"com.example.app\"}")]
    [InlineData("true")]
    public void Requests_with_parameters_or_invalid_json_are_rejected(string payload) =>
        Assert.False(FreezeIsolatedAppsCommandHandler.IsEmptyRequest(payload));
}
