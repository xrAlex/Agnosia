using Agnosia.Android.Shortcuts;
using Xunit;

namespace Agnosia.Unit.Android.Shortcuts;

public sealed class HiddenAppLaunchRequestTests
{
    private const string Package = "example.loyalty";
    private const string Token = "valid-token";
    private static readonly HiddenAppShortcutMetadata Pinned =
        new("shortcut", Package, "example.loyalty.MainActivity", "Loyalty", "icon", Token, false);

    [Theory]
    [InlineData("example.loyalty.MainActivity", false)]
    [InlineData("new.vendor.MainActivity", false)]
    [InlineData(null, true)]
    public void Pinned_shortcut_requests_the_package_independently_of_the_saved_activity(
        string? savedActivity, bool isSystem)
    {
        var metadata = Pinned with { TargetActivity = savedActivity, IsSystem = isSystem };

        Assert.True(HiddenAppLaunchRequest.TryFromPinnedShortcut(Package, Token, metadata, out var request));

        Assert.Equal(new HiddenAppLaunchRequest(Package, "Loyalty", isSystem), request);
    }

    [Theory]
    [InlineData(Package, null)]
    [InlineData(Package, "")]
    [InlineData(Package, "VALID-token")]
    [InlineData("example.other", Token)]
    [InlineData("", Token)]
    public void Stale_or_mismatched_shortcut_cannot_start_an_app(string packageName, string? token)
    {
        Assert.False(HiddenAppLaunchRequest.TryFromPinnedShortcut(packageName, token, Pinned, out var request));
        Assert.Equal(HiddenAppLaunchRequest.Empty, request);
    }

    [Fact]
    public void Shortcut_without_local_metadata_is_rejected()
    {
        Assert.False(HiddenAppLaunchRequest.TryFromPinnedShortcut(Package, Token, null, out var request));
        Assert.Equal(HiddenAppLaunchRequest.Empty, request);
    }
}
