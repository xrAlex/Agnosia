using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using Agnosia.Models;
using Agnosia.Android.Receivers;
using Android.AccessibilityServices;
using Android.Content;
using Android.Content.PM;
using Android.Views.Accessibility;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Packages;

public static partial class AndroidAppInventoryApi
{
    private static readonly Lazy<FrozenSet<string>> KnownVpns = new(() =>
        AndroidVpnAutomationApi.ClientPackageNames.Concat([
            "com.wireguard.android", "net.openvpn.openvpn", "de.blinkt.openvpn",
            "ch.protonvpn.android", "net.mullvad.mullvadvpn", "org.torproject.android",
            "com.cloudflare.onedotonedotonedotone", "org.amnezia.vpn"
        ]).ToFrozenSet(StringComparer.Ordinal));

    private static readonly Lazy<ApkInspectionStore> Inspections = new(() =>
        new(global::Android.App.Application.Context.NoBackupFilesDir?.AbsolutePath is { } path
            ? Path.Combine(path, "risk-engine") : null, KnownVpns.Value));

    private static bool RiskEnabled() => ServiceRegistry.GetRequiredService<LocalStorageManager>()
        .GetBoolean(StorageKeys.RiskEngineEnabled, true);

    internal static void CancelPrivacyChecks()
    {
        Commands.Handlers.QueryAppRiskCommandHandler.CancelPending();
        if (Inspections.IsValueCreated) Inspections.Value.CancelPending();
    }

    // Both the work command and the local bridge dispatch this method off the UI thread.
    internal static Task<AppServiceModel?> QueryAppRiskAsync(Context context, string packageName,
        bool analyzeCode, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var manager = context.PackageManager;
        if (manager is null || !RiskEnabled() || IsCurrentOrInvalidPackage(context, packageName))
            return Task.FromResult<AppServiceModel?>(null);
        var evaluatedAt = DateTimeOffset.UtcNow;
        var app = TryGetApplicationInfo(manager, packageName, AndroidSystemApi.GetInstalledApplicationFlags());
        if (app is null || AndroidWorkProfilePackageClassifier.IsSystemApp(app) || !InstalledHere(context, app) ||
            !TryGetPackageInventoryDetails(context, manager, packageName, ReadSpecialAccessSnapshot(context),
                out _, out var risk, analyzeCode, cancellationToken) || !RiskEnabled())
            return Task.FromResult<AppServiceModel?>(null);
        cancellationToken.ThrowIfCancellationRequested();
        if (analyzeCode)
        {
            // Grants and special access may change while reading DEX. Publish a fresh snapshot
            // with the cached evidence only if the installation still matches.
            evaluatedAt = DateTimeOffset.UtcNow;
            var revision = risk.PrivacyReport?.InstallationId;
            if (!TryGetPackageInventoryDetails(context, manager, packageName, ReadSpecialAccessSnapshot(context),
                    out _, out risk, false, cancellationToken) || revision != risk.PrivacyReport?.InstallationId ||
                !RiskEnabled()) return Task.FromResult<AppServiceModel?>(null);
        }
        return Task.FromResult<AppServiceModel?>(new AppServiceModel
        {
            PackageName = packageName,
            Label = packageName,
            PermissionRiskAvailable = true,
            PermissionRiskLevel = risk.Level,
            RiskyPermissions = risk.RiskyPermissions.ToArray(),
            MatchedPermissionRiskRuleIds = risk.MatchedRuleIds.ToArray(),
            PermissionRiskScore = risk.Score,
            PermissionRiskRawScore = risk.RawScore,
            PermissionRiskConfidence = risk.Confidence,
            PermissionRiskScoreBreakdown = risk.ScoreBreakdown,
            ManifestPermissions = risk.ManifestPermissions.ToArray(),
            RuntimePermissions = risk.RuntimePermissions.ToArray(),
            PermissionRiskFindings = risk.Findings.ToArray(),
            PermissionRiskUnavailableChecks = risk.UnavailableChecks.ToArray(),
            PrivacyReport = risk.PrivacyReport,
            PermissionRiskEvaluatedAtUtc = evaluatedAt
        });
    }

    private sealed record RiskCatalogPass(IReadOnlySet<string> Targets, bool CheckCodeInProfile)
    {
        public string TargetSetId { get; } = ApkInspection.IdentifyTargets(Targets);
    }

    // A later page may switch to Activity after the provider built the list.
    // Re-read pending packages without changing the order of the cached pages.
    internal static void QueueProfileCheck(string packageName)
    {
        Inspections.Value.TryQueueInspection(packageName, () =>
        {
            var context = global::Android.App.Application.Context;
            if (!RiskEnabled() || context.PackageManager is not { } manager ||
                IsCurrentOrInvalidPackage(context, packageName)) return false;
            var app = TryGetApplicationInfo(manager, packageName, AndroidSystemApi.GetInstalledApplicationFlags());
            if (app is null || AndroidWorkProfilePackageClassifier.IsSystemApp(app) || !InstalledHere(context, app)) return false;
            return TryGetPackageInventoryDetails(context, manager, packageName, ReadSpecialAccessSnapshot(context),
                out _, out var risk, analyzeCode: true) && risk.PrivacyReport?.Coverage?.HasMore == true;
        });
    }

    private static AppPermissionRiskAnalysis AddPrivacyEvidence(Context context, PackageManager manager,
        PackageInfo package, ApplicationInfo app, string name, AppPermissionRiskInput input,
        AppPermissionRiskAnalysis baseline, bool? analyzeCode, CancellationToken token, RiskCatalogPass? catalog)
    {
        var requested = package.RequestedPermissions ?? [];
        var flags = package.RequestedPermissionsFlags;
        var explicitRequests = requested.Where((_, index) => !OperatingSystem.IsAndroidVersionAtLeast(34)
            || flags is null || index >= flags.Count ||
            (flags[index] & (int)RequestedPermission.Implicit) == 0);
        var permissions = PrivacyAssessment.DeclaredRequests(explicitRequests);
        var relevant = PrivacyAssessment.RelevantRequests(permissions, input.DeviceSdkVersion,
            input.TargetSdkVersion, input.HasLegacyExternalStorageAccess);
        var potential = relevant.Intersect(input.DeniedPermissions ?? [], StringComparer.Ordinal).ToList();
        void IncludeDisabled(string permission, bool? enabled)
        {
            if (enabled == false && requested.Contains(permission)) potential.Add(permission);
        }
        IncludeDisabled("android.permission.PACKAGE_USAGE_STATS", input.HasUsageStatsAccess);
        IncludeDisabled("android.permission.MANAGE_EXTERNAL_STORAGE", input.HasManageExternalStorageAccess);
        IncludeDisabled("android.permission.SYSTEM_ALERT_WINDOW", input.CanDrawOverlays);
        IncludeDisabled("android.permission.REQUEST_INSTALL_PACKAGES", input.CanRequestPackageInstalls);
        var paths = new[] { app.SourceDir }.Concat(app.SplitSourceDirs ?? []).OfType<string>().ToArray();

        var revision = new ApkRevision(name, package.FirstInstallTime, package.LastUpdateTime,
            RevisionId(package, paths), paths, permissions);
        var store = Inspections.Value;
        var inspection = store.Find(revision);
        var targetsChanged = inspection is not null && analyzeCode != true &&
            inspection.HasDifferentTargets(catalog?.TargetSetId ?? ApkInspection.IdentifyTargets(VpnTargetsInProfile(manager)));
        var inProfile = false;
        var queueCode = catalog?.CheckCodeInProfile == true && (inspection is null ||
            inspection.Evidence.CodeState == ApkCheckState.NotChecked || inspection.Evidence.Resume is not null ||
            targetsChanged || inspection.ShouldRetry);
        if (analyzeCode == true)
        {
            inspection = InspectCode(manager, revision, token);
            if (inspection is null || !CurrentRevision(manager, revision))
                throw new OperationCanceledException("Приложение изменилось во время проверки.");
        }
        else if (catalog is not null && paths.Length > 0 &&
                 (queueCode || inspection is null || inspection is { ShouldRetry: true, Evidence.CodeState: ApkCheckState.NotChecked }))
        {
            // Capture immutable metadata only. No Activity/context references on the background queue.
            inProfile = store.TryQueueInspection(revision.Package, () =>
            {
                if (!RiskEnabled() || global::Android.App.Application.Context.PackageManager is not { } pm)
                    return false;
                if (queueCode)
                    return InspectCode(pm, revision, CancellationToken.None)?.Evidence.Resume is not null;
                store.Inspect(revision, catalog.Targets, false,
                    () => RiskEnabled() && CurrentRevision(pm, revision), CancellationToken.None);
                return false;
            }) && queueCode;
        }

        var category = app.Category switch
        {
            ApplicationCategories.Game => PrivacyCategory.Game,
            ApplicationCategories.Maps => PrivacyCategory.Maps,
            ApplicationCategories.News => PrivacyCategory.News,
            ApplicationCategories.Audio => PrivacyCategory.Audio,
            ApplicationCategories.Video => PrivacyCategory.Video,
            ApplicationCategories.Image => PrivacyCategory.Image,
            _ => PrivacyCategory.Unknown
        };
        var accessibility = input.IsAccessibilityServiceEnabled == true
            ? ReadAccessibilityCapabilities(context, name, app.Uid) : [];
        var visible = inspection is not null && (analyzeCode.HasValue || inspection.Evidence.CodeState != ApkCheckState.NotChecked)
            ? CountVisibleVpns(manager, name, inspection.Evidence.VpnTargets
                .Union(inspection.Evidence.CodeVpnTargets, StringComparer.Ordinal).ToArray()) : null;
        var result = PrivacyAssessment.Apply(baseline, new PrivacyContext(revision.Id, category,
            relevant, potential.ToArray(), accessibility, visible, targetsChanged), inspection, input.TargetSdkVersion, input);
        return inProfile ? result with { PrivacyReport = result.PrivacyReport! with { CheckingInProfile = true } } : result;
    }

    private static ApkInspection? InspectCode(PackageManager manager, ApkRevision revision, CancellationToken token)
    {
        // A queued split can outlive the catalog pass that scheduled it.
        var targets = VpnTargetsInProfile(manager);
        return Inspections.Value.Inspect(revision, targets, true, () =>
            RiskEnabled() && CurrentRevision(manager, revision) && targets.SetEquals(VpnTargetsInProfile(manager)), token);
    }

    private static string RevisionId(PackageInfo package, string[] paths)
    {
        var identity = FormattableString.Invariant(
            $"{package.FirstInstallTime}:{package.LastUpdateTime}:{package.LongVersionCode}:{string.Join('\n', paths)}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    private static bool InstalledHere(Context context, ApplicationInfo app)
    {
        if ((app.Flags & ApplicationInfoFlags.Installed) != 0) return true;
        if (app.PackageName is not { } name || !AgnosiaUtilities.IsProfileOwner(context)) return false;
        using var admin = AgnosiaUtilities.GetAdminComponent(context, typeof(AgnosiaDeviceAdminReceiver));
        return TryIsApplicationHidden(AndroidSystemApi.GetDevicePolicyManager(context), admin, name);
    }

    private static bool StillInstalledForCache(string name)
    {
        // The package may have been replaced since the list was collected.
        var context = global::Android.App.Application.Context;
        if (context.PackageManager is not { } manager || !RiskEnabled()) return true;
        try
        {
            var app = manager.GetApplicationInfo(name, AndroidSystemApi.GetInstalledApplicationFlags());
            if (app is null || (app.Flags & ApplicationInfoFlags.Installed) != 0) return true;
            // An owner can hide a work app without uninstalling it.
            if (!AgnosiaUtilities.IsProfileOwner(context)) return false;
            using var admin = AgnosiaUtilities.GetAdminComponent(context, typeof(AgnosiaDeviceAdminReceiver));
            return AndroidSystemApi.GetDevicePolicyManager(context)?.IsApplicationHidden(admin, name) != false;
        }
        catch (PackageManager.NameNotFoundException) { return false; }
        catch (Exception e) when (AndroidRecoverableException.IsMatch(e)) { return true; }
    }

    private static bool CurrentRevision(PackageManager manager, ApkRevision revision)
    {
        var package = TryGetPackageInfo(manager, revision.Package, AndroidSystemApi.GetInstalledApplicationFlags());
        if (package?.ApplicationInfo is not { } app || AndroidWorkProfilePackageClassifier.IsSystemApp(app) ||
            !InstalledHere(global::Android.App.Application.Context, app)) return false;
        var paths = new[] { app.SourceDir }.Concat(app.SplitSourceDirs ?? []).OfType<string>().ToArray();
        return RevisionId(package, paths) == revision.Id;
    }

    private static IReadOnlySet<string> VpnTargetsInProfile(PackageManager manager)
    {
        var targets = new HashSet<string>(KnownVpns.Value, StringComparer.Ordinal);
        try
        {
            using var intent = new Intent("android.net.VpnService");
            foreach (var match in manager.QueryIntentServices(intent, 0) ?? [])
                if (match.ServiceInfo is { Permission: "android.permission.BIND_VPN_SERVICE",
                        ApplicationInfo: { } app, PackageName: { } name } &&
                    !AndroidWorkProfilePackageClassifier.IsSystemApp(app)) targets.Add(name);
        }
        catch (Exception e) when (AndroidRecoverableException.IsMatch(e)) { }
        return targets;
    }

    private static int? CountVisibleVpns(PackageManager manager, string source, string[] targets)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33) || targets.Length == 0) return null;
        var visible = 0;
        try
        {
            var installed = targets.Where(target => target != source &&
                TryGetApplicationInfo(manager, target, 0) is { } app &&
                !AndroidWorkProfilePackageClassifier.IsSystemApp(app)).Take(64).ToArray();
            if (installed.Length == 0) return null;
            if (OperatingSystem.IsAndroidVersionAtLeast(34))
                return manager.CanPackageQuery(source, installed)?.Count(allowed => allowed);
            foreach (var target in installed)
                if (manager.CanPackageQuery(source, target)) visible++;
            return visible;
        }
        catch (Exception e) when (e is PackageManager.NameNotFoundException || AndroidRecoverableException.IsMatch(e))
        {
            return null;
        }
    }

    private static PrivacySignal[] ReadAccessibilityCapabilities(Context context, string package, int uid)
    {
        try
        {
            if (context.GetSystemService(Context.AccessibilityService) is not AccessibilityManager manager) return [];
            var capabilities = AccessibilityServiceCapabilities.None;
            foreach (var service in manager.GetEnabledAccessibilityServiceList(FeedbackFlags.AllMask) ?? [])
                if (service.ResolveInfo?.ServiceInfo is { } info && info.PackageName == package &&
                    info.ApplicationInfo?.Uid == uid) capabilities |= service.Capabilities;
            var result = new List<PrivacySignal>();
            if (capabilities.HasFlag(AccessibilityServiceCapabilities.CanRetrieveWindowContent))
                result.Add(PrivacySignal.AccessibilityWindows);
            if (capabilities.HasFlag(AccessibilityServiceCapabilities.CanPerformGestures))
                result.Add(PrivacySignal.AccessibilityGestures);
            if (capabilities.HasFlag(AccessibilityServiceCapabilities.CanTakeScreenshot))
                result.Add(PrivacySignal.AccessibilityScreenshots);
            if (capabilities.HasFlag(AccessibilityServiceCapabilities.CanRequestFilterKeyEvents))
                result.Add(PrivacySignal.AccessibilityKeys);
            return result.ToArray();
        }
        catch (Exception e) when (AndroidRecoverableException.IsMatch(e))
        {
            Log.Debug(LogTag, "Accessibility service capabilities unavailable.");
            return [];
        }
    }
}
