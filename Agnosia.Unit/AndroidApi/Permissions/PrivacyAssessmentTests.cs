using Agnosia.Android.Permissions;
using Agnosia.Android.Permissions.Apk;
using Agnosia.Models;
using Xunit;

namespace Agnosia.Unit.AndroidApi.Permissions;

public sealed class PrivacyAssessmentTests
{
    private const string Contacts = "android.permission.READ_CONTACTS";
    private static readonly PrivacyContext Context = new("installation", PrivacyCategory.Unknown, [], [], []);

    private static AppPermissionRiskAnalysis Assess(DexSignals code = DexSignals.None,
        PrivacyContext? context = null, bool maps = false, int sdk = 35, string[]? targets = null)
    {
        var inspection = ApkInspection.Create(new("test.app", 1, 2, "installation", [], []),
            new ApkEvidence
            {
                ManifestState = ApkCheckState.Checked, CodeState = ApkCheckState.Partial,
                Code = code, HasMapIntent = maps, VpnTargets = targets ?? []
            }, null);
        return PrivacyAssessment.Apply(AppPermissionRiskAnalysis.Safe, context ?? Context, inspection, sdk);
    }

    [Fact]
    public void A_service_caller_permission_is_not_an_app_grant()
    {
        var result = AppPermissionRiskCatalog.Analyze(new AppPermissionRiskInput([],
            ServicePermissions: [Contacts, "android.permission.CAMERA"]));
        Assert.Empty(result.ManifestPermissions);
        Assert.Empty(result.Findings);
    }

    [Fact]
    public void Not_granted_and_unavailable_do_not_turn_into_active_access()
    {
        var input = new AppPermissionRiskInput([Contacts], 35, 35, DeniedPermissions: [Contacts]);
        var baseline = AppPermissionRiskCatalog.Analyze(input);
        var assessment = PrivacyAssessment.Apply(baseline, Context with
        {
            Requested = [Contacts], NotGranted = [Contacts]
        }, null, 35);
        Assert.Equal(baseline.Score, assessment.Score);
        Assert.Equal([Contacts], assessment.PrivacyReport!.PotentialPermissions);
        Assert.DoesNotContain(Contacts, assessment.RuntimePermissions);
        Assert.Equal(ApkCheckState.NotChecked, assessment.PrivacyReport.CodeState);
    }

    [Fact]
    public void Outdated_storage_and_unavailable_permissions_are_excluded()
    {
        string[] permissions = ["android.permission.READ_EXTERNAL_STORAGE", "android.permission.READ_MEDIA_IMAGES", Contacts, Contacts];
        Assert.Equal([Contacts, "android.permission.READ_MEDIA_IMAGES"],
            PrivacyAssessment.RelevantRequests(permissions, 35, 35));
        Assert.Equal([Contacts, "android.permission.READ_EXTERNAL_STORAGE"],
            PrivacyAssessment.RelevantRequests(permissions, 31, 31));
    }

    [Fact]
    public void Shared_file_writes_require_legacy_storage_even_for_an_old_target()
    {
        const string write = "android.permission.WRITE_EXTERNAL_STORAGE";
        Assert.Empty(PrivacyAssessment.RelevantRequests([write], 35, 29, false));
        Assert.Empty(PrivacyAssessment.RelevantRequests([write], 35, 29, null));
        Assert.Equal([write], PrivacyAssessment.RelevantRequests([write], 35, 29, true));
        Assert.Empty(PrivacyAssessment.RelevantRequests([write], 35, 30, true));
    }

    [Fact]
    public void Health_and_selected_photos_are_reported_only_on_supported_devices()
    {
        string[] requested = ["android.permission.READ_MEDIA_VISUAL_USER_SELECTED", "android.permission.health.READ_STEPS"];
        Assert.Empty(PrivacyAssessment.RelevantRequests(requested, 33, 33));
        Assert.Equal(requested, PrivacyAssessment.RelevantRequests(requested, 34, 34));
    }

    [Fact]
    public void Local_network_requires_both_new_device_and_target_but_call_permissions_do_not()
    {
        const string network = "android.permission.ACCESS_LOCAL_NETWORK";
        const string handover = "android.permission.ACCEPT_HANDOVER";
        const string voicemail = "com.android.voicemail.permission.ADD_VOICEMAIL";
        string[] permissions = [network, handover, voicemail];
        Assert.Equal([handover, voicemail], PrivacyAssessment.RelevantRequests(permissions, 36, 37));
        Assert.Equal([handover, voicemail], PrivacyAssessment.RelevantRequests(permissions, 37, 36));
        Assert.Equal([handover, network, voicemail], PrivacyAssessment.RelevantRequests(permissions, 37, 37));
    }

    [Theory]
    [InlineData(PrivacyCategory.Game)]
    [InlineData(PrivacyCategory.Maps)]
    [InlineData(PrivacyCategory.News)]
    [InlineData(PrivacyCategory.Audio)]
    [InlineData(PrivacyCategory.Video)]
    [InlineData(PrivacyCategory.Image)]
    public void Explicit_categories_preserve_unusual_call_and_sms_requests(PrivacyCategory category)
    {
        var context = Context with
        {
            Category = category,
            Requested = ["android.permission.READ_SMS", "android.permission.WRITE_CALL_LOG"]
        };
        var signals = Assess(context: context).PrivacyReport!.Signals;
        Assert.Contains(PrivacySignal.UnusualSms, signals);
        Assert.Contains(PrivacySignal.UnusualCallLog, signals);
        Assert.DoesNotContain(PrivacySignal.UnusualBackgroundLocation, signals);
    }

    [Fact]
    public void Service_declarations_do_not_prove_active_vpn_or_screen_access()
    {
        const string assistant = "android.permission.READ_ASSIST_STRUCTURE_SCREEN_CONTENT";
        var input = new AppPermissionRiskInput([assistant, "android.permission.FOREGROUND_SERVICE_MEDIA_PROJECTION"], 37, 37,
            ForegroundServiceTypes: ["mediaProjection"],
            ServicePermissions: ["android.permission.BIND_VPN_SERVICE"],
            IsVpnControlEnabled: false, IsAssistantScreenContentEnabled: false, IsMediaProjectionActive: false);
        var baseline = AppPermissionRiskCatalog.Analyze(input);
        var result = PrivacyAssessment.Apply(baseline, Context, null, 37, input);
        Assert.Contains(PrivacySignal.DeclaredVpnService, result.PrivacyReport!.Signals);
        Assert.Contains(PrivacySignal.DeclaredScreenCapture, result.PrivacyReport.Signals);
        Assert.Contains(PrivacySignal.DeclaredAssistantScreenAccess, result.PrivacyReport.Signals);
        Assert.DoesNotContain("SU-VPN-01", result.MatchedRuleIds);
        Assert.DoesNotContain("SU-SCR-FGS-01", result.MatchedRuleIds);
        Assert.DoesNotContain("SU-ASSIST-SCREEN-01", result.MatchedRuleIds);

        var active = input with
        {
            IsVpnControlEnabled = true, IsAssistantScreenContentEnabled = true, IsMediaProjectionActive = true
        };
        var activeResult = PrivacyAssessment.Apply(AppPermissionRiskCatalog.Analyze(active), Context, null, 37, active);
        Assert.Contains("SU-VPN-01", activeResult.MatchedRuleIds);
        Assert.Contains("SU-SCR-FGS-01", activeResult.MatchedRuleIds);
        Assert.Contains("SU-ASSIST-SCREEN-01", activeResult.MatchedRuleIds);
        Assert.DoesNotContain(PrivacySignal.DeclaredVpnService, activeResult.PrivacyReport!.Signals);
        Assert.DoesNotContain(PrivacySignal.DeclaredScreenCapture, activeResult.PrivacyReport.Signals);
        Assert.DoesNotContain(PrivacySignal.DeclaredAssistantScreenAccess, activeResult.PrivacyReport.Signals);
    }

    [Fact]
    public void Assistant_declaration_is_not_reported_on_older_android()
    {
        var input = new AppPermissionRiskInput(["android.permission.READ_ASSIST_STRUCTURE_SCREEN_CONTENT"], 36, 36);
        var result = PrivacyAssessment.Apply(AppPermissionRiskCatalog.Analyze(input), Context, null, 36, input);
        Assert.DoesNotContain(PrivacySignal.DeclaredAssistantScreenAccess, result.PrivacyReport!.Signals);
    }

    [Fact]
    public void A_vpn_transport_check_alone_does_not_mean_apps_were_queried()
    {
        var result = Assess(DexSignals.VpnTransport);
        Assert.Equal(AppPermissionRiskLevel.Safe, result.Level);
        Assert.Equal([PrivacySignal.VpnTransport], result.PrivacyReport!.Signals);
        Assert.Equal(0, result.Score);
        var manifestOnly = Assess(targets: ["test.vpn"]);
        Assert.Equal(AppPermissionRiskLevel.Safe, manifestOnly.Level);
        Assert.DoesNotContain(PrivacySignal.VpnLookup, manifestOnly.PrivacyReport!.Signals);
    }

    [Fact]
    public void Purpose_uses_explicit_category_and_ignores_names_or_unknown_purpose()
    {
        var requests = Context with { Requested = ["android.permission.READ_SMS", "android.permission.ACCESS_BACKGROUND_LOCATION"] };
        var unknown = Assess(DexSignals.VpnLookup, requests);
        Assert.Equal([PrivacySignal.VpnLookup], unknown.PrivacyReport!.Signals);
        var game = Assess(DexSignals.VpnLookup, requests with { Category = PrivacyCategory.Game }, maps: true);
        Assert.Contains(PrivacySignal.UnusualSms, game.PrivacyReport!.Signals);
        Assert.Contains(PrivacySignal.UnusualBackgroundLocation, game.PrivacyReport.Signals);
        Assert.Contains(PrivacySignal.UnusualVpnLookup, game.PrivacyReport.Signals);
        var maps = Assess(context: requests, maps: true);
        Assert.Equal([PrivacySignal.UnusualSms], maps.PrivacyReport!.Signals);
    }

    [Theory]
    [InlineData((long)(DexSignals.VpnLookup))]
    [InlineData((long)(DexSignals.PackageList | DexSignals.AdvertisingId | DexSignals.InventoryWithIdentifier))]
    [InlineData((long)(DexSignals.PackageList | DexSignals.DeviceId | DexSignals.InventoryWithIdentifier))]
    [InlineData((long)(DexSignals.RemoteCode | DexSignals.DynamicCode))]
    public void Stronger_evidence_survives_partial_code(long flags)
    {
        var assessment = Assess((DexSignals)flags);
        Assert.Equal(ApkCheckState.Partial, assessment.PrivacyReport!.CodeState);
        Assert.Equal(AppPermissionRiskLevel.Dangerous, assessment.Level);
        Assert.Equal(assessment.Score, assessment.ScoreBreakdown.Total);
    }

    [Fact]
    public void Common_system_queries_and_an_old_target_do_not_raise_the_level()
    {
        var result = Assess(DexSignals.ClipboardRead | DexSignals.KeyboardLookup | DexSignals.AccessibilityLookup |
            DexSignals.DeveloperSettings | DexSignals.ProxyLookup | DexSignals.WifiIdentity |
            DexSignals.DeviceCharacteristics | DexSignals.Analytics | DexSignals.Firebase |
            DexSignals.AndroidId | DexSignals.PackageLookup | DexSignals.VpnTransport, sdk: 29);
        Assert.Equal(AppPermissionRiskLevel.Safe, result.Level);
        Assert.Equal(0, result.Score);
        Assert.Contains(PrivacySignal.LegacyInventory, result.PrivacyReport!.Signals);
        Assert.Contains(PrivacySignal.AndroidId, result.PrivacyReport.Signals);
        Assert.DoesNotContain(PrivacySignal.DeviceId, result.PrivacyReport.Signals);
        Assert.Contains(PrivacySignal.ClipboardRead, result.PrivacyReport.Signals);
        Assert.Contains(PrivacySignal.Firebase, result.PrivacyReport.Signals);
    }

    [Fact]
    public void Independent_queries_cannot_imply_joint_profiling_or_a_known_external_package()
    {
        var result = Assess(DexSignals.PackageList | DexSignals.PackageLookup | DexSignals.AndroidId |
            DexSignals.DeviceId | DexSignals.AdvertisingId | DexSignals.Analytics);
        Assert.Equal(AppPermissionRiskLevel.Safe, result.Level);
        Assert.DoesNotContain(PrivacySignal.InventoryWithIdentifier, result.PrivacyReport!.Signals);
        Assert.DoesNotContain(PrivacySignal.PackageLookup, result.PrivacyReport.Signals);
        Assert.Contains(PrivacySignal.PackageLookup,
            Assess(DexSignals.PackageLookup | DexSignals.KnownPackageLookup).PrivacyReport!.Signals);
    }

    [Fact]
    public void Correlated_inventory_signals_count_only_once_even_with_multiple_identifiers()
    {
        var code = DexSignals.PackageList | DexSignals.AndroidId | DexSignals.AdvertisingId |
            DexSignals.DeviceId | DexSignals.VpnLookup | DexSignals.Analytics | DexSignals.Firebase |
            DexSignals.InventoryWithIdentifier;
        var result = Assess(code, sdk: 29);
        Assert.Equal(4, result.Score);
        Assert.Equal(AppPermissionRiskLevel.Dangerous, result.Level);
        var baseline = AppPermissionRiskCatalog.Analyze(["android.permission.QUERY_ALL_PACKAGES"]);
        var apk = ApkInspection.Create(new("test.app", 1, 2, "v1", [], []), new() { Code = code }, null);
        Assert.Equal(baseline.Score, PrivacyAssessment.Apply(baseline, Context, apk, 35).Score);
    }

    [Fact]
    public void Purpose_hints_are_conservative_and_never_change_the_permission_score()
    {
        var revision = new ApkRevision("test.app", 1, 2, "v1", [], []);
        var calculator = new ApkEvidence { ManifestState = ApkCheckState.Checked, HasCalculatorIntent = true };
        var request = Context with { Requested = [Contacts, "android.permission.ACCESS_BACKGROUND_LOCATION"] };
        AppPrivacyReport Evaluate(ApkEvidence evidence)
        {
            var result = PrivacyAssessment.Apply(AppPermissionRiskAnalysis.Safe, request,
                ApkInspection.Create(revision, evidence, null), 35);
            Assert.Equal(0, result.Score);
            return result.PrivacyReport!;
        }
        Assert.Contains(PrivacySignal.UnusualContacts, Evaluate(calculator).Signals);
        Assert.Empty(Evaluate(calculator with { HasMapIntent = true }).Signals);
        Assert.Empty(Evaluate(calculator with { ManifestState = ApkCheckState.Partial }).Signals);
        var video = Assess(context: request with { Category = PrivacyCategory.Video });
        Assert.Equal([PrivacySignal.UnusualBackgroundLocation], video.PrivacyReport!.Signals);
        Assert.Empty(Assess(context: request with { Category = PrivacyCategory.Maps }).PrivacyReport!.Signals);
    }

    [Fact]
    public void Selected_dialer_and_sms_roles_explain_corresponding_requests()
    {
        var input = new AppPermissionRiskInput([], ObservedSignals:
            ["android.observed.DefaultSmsRole", "android.observed.DefaultDialerRole"]);
        var baseline = AppPermissionRiskCatalog.Analyze(input);
        var context = Context with { Category = PrivacyCategory.Video, Requested =
            ["android.permission.READ_SMS", "android.permission.READ_CALL_LOG"] };
        var result = PrivacyAssessment.Apply(baseline, context, null, 35, input);
        Assert.DoesNotContain(PrivacySignal.UnusualSms, result.PrivacyReport!.Signals);
        Assert.DoesNotContain(PrivacySignal.UnusualCallLog, result.PrivacyReport.Signals);
    }

    [Fact]
    public void Dynamic_loading_alone_does_not_establish_remote_execution()
    {
        var result = Assess(DexSignals.DynamicCode | DexSignals.WebBridge | DexSignals.Analytics);
        Assert.Equal(AppPermissionRiskLevel.Safe, result.Level);
        Assert.DoesNotContain(PrivacySignal.RemoteCode, result.PrivacyReport!.Signals);
        Assert.Contains(PrivacySignal.LegacyInventory, Assess(sdk: 29).PrivacyReport!.Signals);
        Assert.DoesNotContain(PrivacySignal.LegacyInventory, Assess(sdk: 0).PrivacyReport!.Signals);
    }
}
