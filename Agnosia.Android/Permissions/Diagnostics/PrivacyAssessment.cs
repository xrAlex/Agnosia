using System.Collections.Frozen;
using Agnosia.Android.Permissions.Apk;
using Agnosia.Models;

namespace Agnosia.Android.Permissions;

internal sealed record PrivacyContext(
    string InstallationId,
    PrivacyCategory Category,
    string[] Requested,
    string[] NotGranted,
    PrivacySignal[] Accessibility,
    int? VisibleVpnCount = null,
    bool TargetsChanged = false);

internal static class PrivacyAssessment
{
    // Restrict "could ask later" to user-controllable access, never a missing platform signature.
    private static readonly FrozenSet<string> Sensitive = new[]
    {
        "ACCESS_FINE_LOCATION", "ACCESS_COARSE_LOCATION", "ACCESS_BACKGROUND_LOCATION",
        "READ_CONTACTS", "WRITE_CONTACTS", "READ_SMS", "RECEIVE_SMS", "SEND_SMS",
        "READ_CALL_LOG", "READ_PHONE_STATE", "READ_PHONE_NUMBERS", "CAMERA", "RECORD_AUDIO",
        "READ_CALENDAR", "READ_MEDIA_IMAGES", "READ_MEDIA_VIDEO", "READ_MEDIA_AUDIO",
        "READ_EXTERNAL_STORAGE", "BLUETOOTH_SCAN", "BLUETOOTH_CONNECT", "NEARBY_WIFI_DEVICES",
        "BODY_SENSORS", "BODY_SENSORS_BACKGROUND", "ACTIVITY_RECOGNITION", "GET_ACCOUNTS",
        "ANSWER_PHONE_CALLS", "CALL_PHONE", "WRITE_CALL_LOG", "WRITE_CALENDAR", "RECEIVE_MMS",
        "RECEIVE_WAP_PUSH", "READ_MEDIA_VISUAL_USER_SELECTED", "ACCESS_MEDIA_LOCATION",
        "UWB_RANGING", "RANGING", "BLUETOOTH_ADVERTISE", "WRITE_EXTERNAL_STORAGE",
        "ACCESS_LOCAL_NETWORK", "ACCEPT_HANDOVER"
    }.Select(name => "android.permission." + name)
        .Append("com.android.voicemail.permission.ADD_VOICEMAIL").ToFrozenSet(StringComparer.Ordinal);

    // History follows explicit declarations. A target SDK change can make a permission
    // ineffective without removing it from the manifest.
    public static string[] DeclaredRequests(IEnumerable<string> requested) =>
        requested.Where(p => Sensitive.Contains(p) || IsHealthPermission(p) || IsSpecialAccess(p))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static bool IsSpecialAccess(string permission) => permission is
        "android.permission.QUERY_ALL_PACKAGES" or "android.permission.PACKAGE_USAGE_STATS" or
        "android.permission.SYSTEM_ALERT_WINDOW" or "android.permission.MANAGE_EXTERNAL_STORAGE" or
        "android.permission.REQUEST_INSTALL_PACKAGES";

    private static bool IsHealthPermission(string permission) =>
        permission.StartsWith("android.permission.health.READ_", StringComparison.Ordinal) ||
        permission.StartsWith("android.permission.health.WRITE_", StringComparison.Ordinal);

    public static string[] RelevantRequests(IEnumerable<string> requested, int deviceSdk, int targetSdk,
        bool? legacyStorage = null) =>
        requested.Where(p => (Sensitive.Contains(p) || deviceSdk >= 34 && IsHealthPermission(p)) && p switch
        {
            "android.permission.READ_EXTERNAL_STORAGE" => deviceSdk < 33 || targetSdk is > 0 and < 33,
            "android.permission.WRITE_EXTERNAL_STORAGE" => targetSdk is > 0 and <= 29 && legacyStorage == true,
            "android.permission.READ_MEDIA_VISUAL_USER_SELECTED" => deviceSdk >= 34,
            "android.permission.RANGING" => deviceSdk >= 36,
            "android.permission.ACCESS_LOCAL_NETWORK" => deviceSdk >= 37 && targetSdk >= 37,
            "android.permission.BODY_SENSORS_BACKGROUND" => deviceSdk >= 33 && (deviceSdk < 36 || targetSdk < 36),
            "android.permission.READ_MEDIA_IMAGES" or "android.permission.READ_MEDIA_VIDEO" or
                "android.permission.READ_MEDIA_AUDIO" or "android.permission.NEARBY_WIFI_DEVICES" => deviceSdk >= 33,
            "android.permission.BODY_SENSORS" => deviceSdk < 36 || targetSdk < 36,
            _ => true
        }).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    public static AppPermissionRiskAnalysis Apply(AppPermissionRiskAnalysis baseline, PrivacyContext context,
        ApkInspection? inspection, int targetSdk, AppPermissionRiskInput? input = null)
    {
        var evidence = inspection?.Evidence ?? new ApkEvidence();
        var code = evidence.Code;
        var signals = new HashSet<PrivacySignal>(context.Accessibility);
        if (inspection is not null) signals.UnionWith(inspection.Changes);
        var broadVisibility = baseline.MatchedRuleIds.Any(id => id is "SU-PROF-INVENTORY-01" or "CR-PROF-INVENTORY-01");
        if (targetSdk is > 0 and < 30 && !broadVisibility) signals.Add(PrivacySignal.LegacyInventory);
        if (evidence.QueriesVpnServices) signals.Add(PrivacySignal.QueriesVpnServices);
        // A service declaration describes a feature, never active capture or VPN control.
        if (input?.ServicePermissions?.Contains("android.permission.BIND_VPN_SERVICE") == true &&
            !baseline.MatchedRuleIds.Contains("SU-VPN-01"))
            signals.Add(PrivacySignal.DeclaredVpnService);
        if (input?.ForegroundServiceTypes?.Contains("mediaProjection") == true &&
            !baseline.MatchedRuleIds.Any(id => id is "CR-SCR-01" or "SU-SCR-FGS-01"))
            signals.Add(PrivacySignal.DeclaredScreenCapture);
        if (input is { DeviceSdkVersion: >= 37 } &&
            input.RequestedPermissions?.Contains("android.permission.READ_ASSIST_STRUCTURE_SCREEN_CONTENT") == true &&
            !baseline.MatchedRuleIds.Contains("SU-ASSIST-SCREEN-01"))
            signals.Add(PrivacySignal.DeclaredAssistantScreenAccess);

        void Include(DexSignals flag, PrivacySignal signal)
        {
            if (code.HasFlag(flag)) signals.Add(signal);
        }
        Include(DexSignals.PackageList, PrivacySignal.PackageList);
        Include(DexSignals.KnownPackageLookup, PrivacySignal.PackageLookup);
        Include(DexSignals.VpnLookup, PrivacySignal.VpnLookup);
        Include(DexSignals.VpnTransport, PrivacySignal.VpnTransport);
        Include(DexSignals.VpnServiceLookup, PrivacySignal.VpnServiceLookup);
        Include(DexSignals.DynamicCode, PrivacySignal.DynamicCode);
        Include(DexSignals.RemoteCode, PrivacySignal.RemoteCode);
        Include(DexSignals.Analytics, PrivacySignal.Analytics);
        Include(DexSignals.AdvertisingId, PrivacySignal.AdvertisingId);
        Include(DexSignals.WebBridge, PrivacySignal.WebBridge);
        Include(DexSignals.UsageHistory, PrivacySignal.UsageHistory);
        Include(DexSignals.DeviceId, PrivacySignal.DeviceId);

        Include(DexSignals.AndroidId, PrivacySignal.AndroidId);
        Include(DexSignals.ClipboardRead, PrivacySignal.ClipboardRead);
        Include(DexSignals.KeyboardLookup, PrivacySignal.KeyboardLookup);
        Include(DexSignals.AccessibilityLookup, PrivacySignal.AccessibilityLookup);
        Include(DexSignals.DeveloperSettings, PrivacySignal.DeveloperSettings);
        Include(DexSignals.ProxyLookup, PrivacySignal.ProxyLookup);
        Include(DexSignals.WifiIdentity, PrivacySignal.WifiIdentity);
        Include(DexSignals.DeviceCharacteristics, PrivacySignal.DeviceCharacteristics);
        Include(DexSignals.Firebase, PrivacySignal.Firebase);
        Include(DexSignals.AppsFlyer, PrivacySignal.AppsFlyer);
        Include(DexSignals.Adjust, PrivacySignal.Adjust);
        Include(DexSignals.AppMetrica, PrivacySignal.AppMetrica);
        Include(DexSignals.MyTracker, PrivacySignal.MyTracker);
        Include(DexSignals.Amplitude, PrivacySignal.Amplitude);
        Include(DexSignals.Mixpanel, PrivacySignal.Mixpanel);
        Include(DexSignals.InventoryWithIdentifier, PrivacySignal.InventoryWithIdentifier);
        Include(DexSignals.NetworkChecks, PrivacySignal.NetworkChecks);
        Include(DexSignals.DeviceProfile, PrivacySignal.DeviceProfile);

        // Context can explain a concern, but must never cancel an actual capability.
        var category = context.Category;
        if (category == PrivacyCategory.Unknown && evidence.ManifestState == ApkCheckState.Checked &&
            evidence.HasMapIntent != evidence.HasCalculatorIntent)
            category = evidence.HasMapIntent ? PrivacyCategory.Maps : PrivacyCategory.Calculator;
        AddUnusualRequests(category, context.Requested, baseline, signals);

        // Different observations of the same capability count only once.
        var score = broadVisibility ? 0 : InventoryScore(code, evidence.VpnTargets.Length);
        if (code.HasFlag(DexSignals.RemoteCode)) score += 4;

        var report = new AppPrivacyReport
        {
            InstallationId = context.InstallationId,
            Category = category,
            RetryRecommended = context.TargetsChanged || inspection?.ShouldRetry == true,
            ManifestState = evidence.ManifestState,
            CodeState = evidence.CodeState,
            Coverage = evidence.Coverage,
            VpnTargetCount = evidence.VpnTargets.Length,
            VisibleVpnCount = context.VisibleVpnCount,
            Signals = signals.Order().ToArray(),
            PotentialPermissions = context.NotGranted,
            AddedPermissions = inspection?.AddedPermissions ?? [],
            RemovedPermissions = inspection?.RemovedPermissions ?? []
        };
        var total = baseline.Score + score;
        return baseline with
        {
            PrivacyReport = report,
            Score = total,
            RawScore = baseline.RawScore + score,
            ScoreBreakdown = baseline.ScoreBreakdown with
            {
                DataSensitivityScore = baseline.ScoreBreakdown.DataSensitivityScore + score
            },
            Level = baseline.Level == AppPermissionRiskLevel.Safe && total >= 4
                ? AppPermissionRiskLevel.Dangerous : baseline.Level,
            Confidence = score > 0 && baseline.Level == AppPermissionRiskLevel.Safe
                ? AppPermissionRiskConfidence.Medium : baseline.Confidence
        };
    }

    private static int InventoryScore(DexSignals code, int declaredTargets)
    {
        // The target SDK describes what Android may allow. It does not establish that a list is requested.
        // Only the reader can establish proximity. Flags from unrelated methods, DEX files,
        // SDKs or splits must not combine into an elevated risk here.
        if (code.HasFlag(DexSignals.VpnLookup) || code.HasFlag(DexSignals.InventoryWithIdentifier)) return 4;
        if (code.HasFlag(DexSignals.PackageList) ||
            declaredTargets > 1 && code.HasFlag(DexSignals.VpnServiceLookup)) return 1;
        return 0;
    }

    private static void AddUnusualRequests(PrivacyCategory category, string[] requested,
        AppPermissionRiskAnalysis baseline, HashSet<PrivacySignal> signals)
    {
        if (category == PrivacyCategory.Unknown) return;
        if (!baseline.MatchedRuleIds.Contains("SU-SMS-ROLE-01") && requested.Any(p => p is
            "android.permission.READ_SMS" or "android.permission.RECEIVE_SMS" or "android.permission.SEND_SMS"))
            signals.Add(PrivacySignal.UnusualSms);
        if (!baseline.MatchedRuleIds.Contains("SU-CALL-ROLE-01") && requested.Any(p => p is
            "android.permission.READ_CALL_LOG" or "android.permission.WRITE_CALL_LOG"))
            signals.Add(PrivacySignal.UnusualCallLog);
        if (category is PrivacyCategory.Game or PrivacyCategory.Video or PrivacyCategory.Calculator &&
            requested.Contains("android.permission.ACCESS_BACKGROUND_LOCATION"))
            signals.Add(PrivacySignal.UnusualBackgroundLocation);
        if (category == PrivacyCategory.Calculator &&
            requested.Any(p => p is "android.permission.READ_CONTACTS" or "android.permission.WRITE_CONTACTS"))
            signals.Add(PrivacySignal.UnusualContacts);
        if (category == PrivacyCategory.Game && signals.Contains(PrivacySignal.VpnLookup))
            signals.Add(PrivacySignal.UnusualVpnLookup);
    }
}
