using System.Xml;
using Xunit;
using Handler = Agnosia.Android.Platform.WorkProfileSystemComponentPolicy.Handler;
using Policy = Agnosia.Android.Platform.WorkProfileSystemComponentPolicy;
using PackageState = Agnosia.Android.Platform.WorkProfileSystemComponentPolicy.PackageState;

namespace Agnosia.Unit.Android.Platform;

public sealed class WorkProfileSystemComponentPolicyTests
{
    private static readonly PackageState MissingService = new(
        IsSystem: true, Installed: false, Enabled: true, Suspended: false, Hidden: false);

    [Fact]
    public void Only_the_NFC_daemon_can_claim_the_dispatch_grant()
    {
        const string handover = "android.permission.NFC_HANDOVER_STATUS";
        string[] service = [Policy.DispatchNfc, handover];
        Assert.True(Policy.IsNfcService("android.uid.nfc", service));
        Assert.False(Policy.IsNfcService("android.uid.bluetooth", service));
        Assert.False(Policy.IsNfcService(null, service));
        Assert.False(Policy.IsNfcService("android.uid.nfc", null));
        Assert.False(Policy.IsNfcService("android.uid.nfc", [Policy.DispatchNfc]));
        Assert.False(Policy.IsNfcService("android.uid.nfc", [handover, "android.permission.NFC"]));
    }

    [Theory]
    [InlineData("com.google.android.documentsui")]
    [InlineData("com.android.documentsui")]
    [InlineData("vendor.system.storagepicker")]
    public void Picker_must_support_open_create_and_tree_locally_under_the_same_package(string picker)
    {
        var handler = new Handler(picker, "Pick", "PickerTarget");
        var forwarder = new Handler("android", "ForwardIntentToParent");
        var other = new Handler("other", "Other");
        var match = Policy.DocumentPicker([forwarder, handler, handler, other],
            [handler, other], [handler, forwarder, other, new Handler(picker, "Tree")], name => name == picker);
        Assert.NotNull(match);
        Assert.Equal(picker, match.Package);
        Assert.True(match.Activities.SetEquals(["Pick", "PickerTarget", "Tree"]));
        Assert.Null(Policy.DocumentPicker([forwarder], [handler], [handler], _ => true));
        Assert.Null(Policy.DocumentPicker([handler], [], [handler], _ => true));
        Assert.Null(Policy.DocumentPicker([handler], [handler], [other], _ => true));
        Assert.Null(Policy.DocumentPicker([handler], [handler], [handler], _ => false));
        Assert.Null(Policy.DocumentPicker([handler, other], [other, handler], [handler, other], _ => true));
    }

    [Theory]
    [InlineData("<webviewprovider packageName='vendor.engine' availableByDefault='true'/>", "vendor.engine")]
    [InlineData("<webviewprovider packageName='beta' availableByDefault='false'/>", null)]
    [InlineData("<webviewprovider packageName='beta'/>", null)]
    [InlineData("<webviewprovider availableByDefault='true'/>", null)]
    [InlineData("<unknown packageName='vendor.other' availableByDefault='true'/>", null)]
    [InlineData("<webviewprovider packageName='a' availableByDefault='true'/><webviewprovider packageName='b' availableByDefault='true'/>", null)]
    [InlineData("<webviewprovider packageName='a' availableByDefault='true'><signature>abc</signature></webviewprovider><webviewprovider packageName='beta'/>", "a")]
    public void Only_a_unique_default_WebView_provider_from_the_firmware_is_eligible(string entries, string? expected)
    {
        using var input = new StringReader($"<webviewproviders>{entries}</webviewproviders>");
        using var config = XmlReader.Create(input);
        Assert.Equal(expected, Policy.DefaultWebViewPackage(config));
    }

    [Fact]
    public void Rejects_ambiguous_packages_and_framework_forwarders()
    {
        Assert.Null(Policy.SinglePackage([]));
        Assert.Null(Policy.SinglePackage([" ", "android"]));
        Assert.Null(Policy.SinglePackage(["one", "two"]));
        Assert.Equal("vendor.core", Policy.SinglePackage(["android", "vendor.core", "vendor.core"]));
    }

    [Fact]
    public void Restores_only_the_missing_firmware_service_once_across_policy_refreshes()
    {
        var state = MissingService;
        var enabled = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            var result = Policy.EnsureComponent(true, true, () => "vendor.core",
                package =>
                {
                    Assert.Equal("vendor.core", package);
                    return state;
                },
                package =>
                {
                    enabled.Add(package);
                    state = state with { Installed = true };
                });
            Assert.Equal(i == 0 ? Policy.Result.Installed : Policy.Result.Skipped, result);
        }

        Assert.Equal("vendor.core", Assert.Single(enabled));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Does_not_report_success_when_android_silently_refuses_or_the_package_disappears(bool stillListed)
    {
        var calls = 0;
        var result = Policy.EnsureComponent(true, true, () => "com.android.nfc",
            _ => calls == 0 || stillListed ? MissingService : null, _ => calls++);

        Assert.Equal(1, calls);
        Assert.Equal(Policy.Result.NotConfirmed, result);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void Does_not_query_or_change_packages_outside_an_eligible_profile(bool managed, bool owner)
    {
        var result = Policy.EnsureComponent(managed, owner, () => throw new InvalidOperationException("Unexpected discovery"),
            _ => throw new InvalidOperationException("Unexpected query"),
            _ => Assert.Fail("Unexpected installation"));
        Assert.Equal(Policy.Result.Skipped, result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("android")]
    public void Skips_unavailable_components_before_querying_state(string? name)
    {
        var result = Policy.EnsureComponent(true, true, () => name,
            _ => throw new InvalidOperationException("Unexpected query"), _ => Assert.Fail("Unexpected installation"));
        Assert.Equal(Policy.Result.Skipped, result);
    }

    [Fact]
    public void Leaves_unknown_non_system_already_installed_and_restricted_packages_untouched()
    {
        PackageState?[] states =
        [
            null,
            MissingService with { IsSystem = false },
            MissingService with { Installed = true },
            MissingService with { Enabled = false },
            MissingService with { Hidden = true },
            MissingService with { Suspended = true },
            MissingService with { Installed = true, Hidden = true }
        ];

        foreach (var state in states)
        {
            var result = Policy.EnsureComponent(true, true, () => "vendor.system", _ => state,
                _ => Assert.Fail($"Unexpected installation for {state}"));
            Assert.Equal(Policy.Result.Skipped, result);
        }
    }
}
