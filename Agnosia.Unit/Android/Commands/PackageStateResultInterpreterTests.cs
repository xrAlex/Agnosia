using System.Text.Json;
using Agnosia.Android.Commands;
using Xunit;

namespace Agnosia.Unit.Android.Commands;

public sealed class PackageStateResultInterpreterTests
{
    private const string PackageName = "com.example.notes";

    [Fact]
    public void Failed_hide_is_preserved_across_transport_and_never_confirms_manual_visibility()
    {
        var result = CreateSuccess(new PackageStateResult(PackageName, true, false, "active",
            AwaitingHide: true, HidePending: true, HideFailed: true));
        var snapshot = PackageStateResultInterpreter.ReadSnapshot(result, PackageName);
        Assert.True(snapshot.HidePending);
        Assert.True(snapshot.HideFailed);
        Assert.False(snapshot.ConfirmsManualVisibility(false));
    }

    [Fact]
    public void ReadSnapshot_ReturnsPersistedLaunchIdentityAndRecoveryAcknowledgement()
    {
        var result = CreateSuccess(new PackageStateResult(
            PackageName,
            true,
            true,
            "launch-a",
            true));

        var snapshot = PackageStateResultInterpreter.ReadSnapshot(result, PackageName);

        Assert.True(snapshot.Result.Succeeded);
        Assert.True(snapshot.Installed);
        Assert.True(snapshot.Hidden);
        Assert.Equal("launch-a", snapshot.LaunchId);
        Assert.True(snapshot.RecoveryAcknowledged);
    }

    [Fact]
    public void Manual_unfreeze_requires_confirmed_cancellation_of_automatic_hiding()
    {
        var visible = new PackageStateResult(PackageName, true, false, LaunchId: "unacknowledged-callback");

        Assert.False(Read(visible).ConfirmsManualVisibility(false));
        Assert.False(Read(visible with { AwaitingHide = true }).ConfirmsManualVisibility(false));
        Assert.True(Read(visible with { AwaitingHide = false }).ConfirmsManualVisibility(false));
        Assert.False(Read(visible with { AwaitingHide = false, Installed = false }).ConfirmsManualVisibility(false));
        Assert.False(Read(visible with { AwaitingHide = false, Hidden = true }).ConfirmsManualVisibility(false));
        Assert.True(Read(visible with { Hidden = true }).ConfirmsManualVisibility(true));

        static PackageStateSnapshot Read(PackageStateResult state) =>
            PackageStateResultInterpreter.ReadSnapshot(CreateSuccess(state), PackageName);
    }

    [Fact]
    public void Interpret_AcceptsInstalledPackageWithExpectedHiddenState()
    {
        var result = CreateSuccess(new PackageStateResult(PackageName, true, true));

        var interpreted = PackageStateResultInterpreter.Interpret(result, PackageName, expectedHidden: true);

        Assert.True(interpreted.Succeeded);
    }

    [Fact]
    public void Interpret_RejectsFailedTransportResult()
    {
        var result = AndroidCommandResultEnvelope.Failure(
            Guid.NewGuid(),
            AndroidCommandKind.QueryPackageState,
            AndroidCommandTransportKind.Activity,
            "Work profile unavailable",
            "transport_failed",
            TimeSpan.Zero,
            string.Empty);

        var interpreted = PackageStateResultInterpreter.Interpret(result, PackageName, expectedHidden: true);

        Assert.False(interpreted.Succeeded);
        Assert.Equal("Work profile unavailable", interpreted.Message);
    }

    [Theory]
    [InlineData("com.example.other", true, true)]
    [InlineData(PackageName, false, true)]
    [InlineData(PackageName, true, false)]
    public void Interpret_RejectsMismatchedPackageState(string actualPackage, bool installed, bool hidden)
    {
        var result = CreateSuccess(new PackageStateResult(actualPackage, installed, hidden));

        var interpreted = PackageStateResultInterpreter.Interpret(result, PackageName, expectedHidden: true);

        Assert.False(interpreted.Succeeded);
    }

    [Fact]
    public void Interpret_RejectsResultFromUntrustedTransport()
    {
        var result = CreateSuccess(new PackageStateResult(PackageName, true, true)) with
        {
            Transport = AndroidCommandTransportKind.DirectLocal
        };

        var interpreted = PackageStateResultInterpreter.Interpret(result, PackageName, expectedHidden: true);

        Assert.False(interpreted.Succeeded);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-json")]
    public void Interpret_RejectsMissingOrMalformedPayload(string? payloadJson)
    {
        var result = CreateSuccess(new PackageStateResult(PackageName, true, true)) with
        {
            PayloadJson = payloadJson
        };

        var interpreted = PackageStateResultInterpreter.Interpret(result, PackageName, expectedHidden: true);

        Assert.False(interpreted.Succeeded);
    }

    private static AndroidCommandResultEnvelope CreateSuccess(PackageStateResult state)
    {
        return AndroidCommandResultEnvelope.Success(
            Guid.NewGuid(),
            AndroidCommandKind.QueryPackageState,
            AndroidCommandTransportKind.Activity,
            JsonSerializer.Serialize(state),
            "Package state queried",
            TimeSpan.Zero,
            string.Empty);
    }
}
