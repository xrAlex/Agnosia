using Agnosia.Models;
using Agnosia.Android.Services;
using Android.App.Admin;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Provider;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Packages;

public static partial class AndroidAppInventoryApi
{
    private const string LogTag = "AndroidAppInventory";
    private const int AppOpModeForeground = 4;
    private const string ManageExternalStorageOp = "android:manage_external_storage";
    private const string LegacyStorageOp = "android:legacy_storage";
    private const string RequestInstallPackagesOp = "android:request_install_packages";
    private const string ScheduleExactAlarmOp = "android:schedule_exact_alarm";
    private const string UsageStatsOp = "android:get_usage_stats";
    private const string SystemAlertWindowOp = "android:system_alert_window";
    public static List<AppServiceModel> QueryInstalledApps(
        Context context,
        PackageManager packageManager,
        DevicePolicyManager? policyManager,
        ComponentName? admin,
        bool showAll,
        CancellationToken cancellationToken = default,
        AppInventoryQueryOptions? options = null,
        IReadOnlyList<string>? knownPackageNames = null)
    {
        options ??= AppInventoryQueryOptions.Full;
        var isRiskEngineEnabled = ServiceRegistry.GetRequiredService<LocalStorageManager>().GetBoolean(StorageKeys.RiskEngineEnabled, true);
        var apps = QueryApplicationInventory(
            context, packageManager, policyManager, admin, knownPackageNames, cancellationToken);
        var models = new List<AppServiceModel>(apps.Count);
        var installedPackageNames = new HashSet<string>(StringComparer.Ordinal);
        var internetBlockedPackages = LockdownInternetAccessPolicy.ResolveActiveBlockedPackages(
            LockdownSettingsStore.IsEnabled(), LockdownSettingsStore.LoadBlockedPackages());
        var specialAccess = isRiskEngineEnabled ? ReadSpecialAccessSnapshot(context) : SpecialAccessSnapshot.Empty;
        var catalog = isRiskEngineEnabled
            ? new RiskCatalogPass(VpnTargetsInProfile(packageManager), options.CheckCodeInProfile) : null;
        var packagesAwaitingHide = HiddenAppSessionMonitorService.GetPackagesAwaitingHide();
        var self = context.PackageName;
        var nonSystemCount = 0;
        foreach (var app in apps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isSystem = AndroidWorkProfilePackageClassifier.IsSystemApp(app);
            if (!isSystem) nonSystemCount++;

            var packageName = app.PackageName;
            if (string.IsNullOrWhiteSpace(packageName)) continue;
            installedPackageNames.Add(packageName);

            // Keep the full set for cache pruning, but skip policy IPC for filtered packages.
            if ((!showAll && isSystem) || string.Equals(packageName, self, StringComparison.Ordinal)) continue;

            if (TryCreateModel(
                    context,
                    packageManager,
                    policyManager,
                    admin,
                    app,
                    packageName,
                    isSystem,
                    showAll,
                    specialAccess,
                    internetBlockedPackages,
                    packagesAwaitingHide,
                    catalog,
                    options) is { } model)
                models.Add(model);
        }

        AndroidAppIconResolver.PruneMemoryIconCache(installedPackageNames);
        if (isRiskEngineEnabled && self is not null && installedPackageNames.Contains(self) &&
            context.CheckSelfPermission(global::Android.Manifest.Permission.QueryAllPackages) == Permission.Granted)
        {
            var current = models.Where(m => m.IsInstalled || m.IsHidden).Select(m => m.PackageName)
                .ToHashSet(StringComparer.Ordinal);
            _ = Inspections.Value.QueuePrune(package => current.Contains(package) || StillInstalledForCache(package), current);
        }
        models.Sort(static (left, right) => StringComparer.CurrentCultureIgnoreCase.Compare(left.Label, right.Label));
        Log.Info(LogTag,
            $"App inventory built. user={Process.MyUserHandle()}, enumerated={apps.Count}, nonSystemEnumerated={nonSystemCount}, listed={models.Count}, hiddenListed={models.Count(app => app.IsHidden)}, showAll={showAll}, riskEngine={isRiskEngineEnabled}.");
        return models;
    }

    private static IReadOnlyList<ApplicationInfo> QueryApplicationInventory(
        Context context,
        PackageManager packageManager,
        DevicePolicyManager? policyManager,
        ComponentName? admin,
        IReadOnlyList<string>? knownPackageNames,
        CancellationToken cancellationToken)
    {
        var flags = AndroidSystemApi.GetInstalledApplicationFlags();
        return PackageInventoryQuery.Read<ApplicationInfo>(
            () =>
            {
                var apps = packageManager.GetInstalledApplications(flags).ToArray();
                if (apps.Length > 0) return apps;

                var queryAllGranted = context.CheckSelfPermission(global::Android.Manifest.Permission.QueryAllPackages)
                                      == Permission.Granted;
                var selfVisible = context.PackageName is { } packageName
                                  && TryGetApplicationInfo(packageManager, packageName, flags) is not null;
                Log.Warn(LogTag,
                    $"Application inventory unexpectedly empty. user={Process.MyUserHandle()}, uid={Process.MyUid()}, flags={(int)flags}, queryAllGranted={queryAllGranted}, selfVisible={selfVisible}, knownCandidates={knownPackageNames?.Count ?? 0}.");
                return apps;
            },
            cancellationToken,
            knownPackageNames is { Count: > 0 }
                ? () => QueryKnownWorkPackages(
                    context.PackageName, packageManager, policyManager, admin, flags, knownPackageNames,
                    cancellationToken)
                : null);
    }

    private static IReadOnlyList<ApplicationInfo> QueryKnownWorkPackages(
        string? ownPackageName,
        PackageManager packageManager,
        DevicePolicyManager? policyManager,
        ComponentName? admin,
        PackageInfoFlags flags,
        IReadOnlyList<string> knownPackageNames,
        CancellationToken cancellationToken)
    {
        var apps = PackageInventoryQuery.ReadKnownPackages(
            knownPackageNames,
            name =>
        {
            ApplicationInfo app;
            try
            {
                app = packageManager.GetApplicationInfo(name, flags);
            }
            catch (PackageManager.NameNotFoundException)
            {
                return null;
            }
            catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
            {
                Log.Warn(LogTag,
                    $"Known work package lookup failed. package={name}, error={exception.GetType().Name}.");
                throw new PackageInventoryUnavailableException();
            }

            if (app is null || !string.Equals(app.PackageName, name, StringComparison.Ordinal)) return null;
            var installed = (app.Flags & ApplicationInfoFlags.Installed) != 0;
            if (installed) return app;
            if (policyManager is null || admin is null) return null;
            try
            {
                return policyManager.IsApplicationHidden(admin, name) ? app : null;
            }
            catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
            {
                Log.Warn(LogTag,
                    $"Known work package hidden-state lookup failed. package={name}, error={exception.GetType().Name}.");
                throw new PackageInventoryUnavailableException();
            }
        }, cancellationToken);

        // A self-only result is indistinguishable from broken per-name package visibility.
        // It must not silently replace an existing catalog with an empty user-app list.
        if (apps.All(app => string.Equals(app.PackageName, ownPackageName, StringComparison.Ordinal)))
            throw new PackageInventoryUnavailableException();

        Log.Info(LogTag,
            $"Island-style work inventory lookup completed. user={Process.MyUserHandle()}, candidates={knownPackageNames.Count}, found={apps.Count}, flags={(int)flags}.");
        return apps;
    }

    public static byte[]? LoadAppIconPng(
        Context context,
        PackageManager packageManager,
        string packageName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsCurrentOrInvalidPackage(context, packageName)) return null;

        try
        {
            if (!TryGetPackageIdentity(packageManager, packageName, out var identity)) return null;

            var app = TryGetApplicationInfo(packageManager, packageName,
                          AndroidSystemApi.GetInstalledApplicationFlags())
                      ?? packageManager.GetApplicationInfo(packageName, PackageInfoFlags.MatchDisabledComponents);
            cancellationToken.ThrowIfCancellationRequested();
            if (AndroidWorkProfilePackageClassifier.IsSystemApp(app)) return null;

            return AndroidAppIconResolver.ResolveAppIconPng(
                context,
                packageManager,
                app,
                packageName,
                identity,
                cancellationToken);
        }
        catch (Exception exception) when (exception is PackageManager.NameNotFoundException
                                              or InvalidOperationException
                                          || AndroidRecoverableException.IsMatch(exception))
        {
            return null;
        }
    }

    internal static byte[]? TryLoadMatchingWidgetIcon(Context context, PackageManager manager,
        string packageName, long versionCode, long? workProfileSerial = null)
    {
        // A serial is supplied only for the background fallback in the personal profile.
        // That path must know the installed version before it can reuse shared APK resources.
        if (workProfileSerial is < 0 || workProfileSerial.HasValue && versionCode <= 0
            || IsCurrentOrInvalidPackage(context, packageName)) return null;
        var flags = AndroidSystemApi.GetInstalledApplicationFlags();
        try
        {
            using var info = TryGetPackageInfo(manager, packageName, flags)
                             ?? (workProfileSerial is null ? TryGetPackageInfo(manager, packageName, 0) : null);
            var app = info?.ApplicationInfo;
            if (info is not null && versionCode > 0 && info.LongVersionCode != versionCode) return null;
            if (app is null && workProfileSerial is { } profileSerial)
            {
                // A work-only package may be invisible to the personal PackageManager.
                // Use only the provisioned profile, never another associated user.
                if (AndroidSystemApi.GetUserManager(context)?.GetUserForSerialNumber(profileSerial) is not { } work
                    || context.GetSystemService(Context.LauncherAppsService) is not LauncherApps launcher) return null;
                app = launcher.GetApplicationInfo(packageName, flags, work);
                if (app?.SourceDir is not { Length: > 0 } path) return null;
                using var archive = manager.GetPackageArchiveInfo(path, 0);
                if (archive?.PackageName != packageName || archive.LongVersionCode != versionCode) return null;
            }
            if (app is null || workProfileSerial.HasValue && app.Icon == 0
                || AndroidWorkProfilePackageClassifier.IsSystemApp(app)) return null;
            return AndroidAppIconResolver.TryRenderWidgetIcon(context, manager, app, packageName);
        }
        catch (Exception exception) when (exception is PackageManager.NameNotFoundException
                                          or InvalidOperationException || AndroidRecoverableException.IsMatch(exception))
        {
            return null;
        }
    }

    public static byte[]? TryLoadCachedAppIconPng(
        Context context,
        PackageManager packageManager,
        string packageName) => TryLoadCachedAppIconPng(context, packageManager, packageName, out _);

    internal static byte[]? TryLoadCachedAppIconPng(
        Context context, PackageManager packageManager, string packageName, out long versionCode)
    {
        versionCode = 0;
        if (IsCurrentOrInvalidPackage(context, packageName)) return null;

        try
        {
            var app = TryGetApplicationInfo(packageManager, packageName,
                AndroidSystemApi.GetInstalledApplicationFlags());
            if (app is not null && AndroidWorkProfilePackageClassifier.IsSystemApp(app)) return null;

            if (!TryGetPackageIdentity(packageManager, packageName, out var identity)
                || !AndroidAppIconResolver.TryLoadCachedAppIconPng(context, packageName, identity, out var cachedIcon))
                return null;
            versionCode = identity.VersionCode;
            return cachedIcon;
        }
        catch (Exception exception) when (exception is PackageManager.NameNotFoundException
                                              or InvalidOperationException
                                          || AndroidRecoverableException.IsMatch(exception))
        {
            return null;
        }
    }

    private static AppServiceModel? TryCreateModel(
        Context context,
        PackageManager packageManager,
        DevicePolicyManager? policyManager,
        ComponentName? admin,
        ApplicationInfo app,
        string packageName,
        bool isSystem,
        bool showAll,
        SpecialAccessSnapshot specialAccess,
        HashSet<string> internetBlockedPackages,
        HashSet<string> packagesAwaitingHide,
        RiskCatalogPass? catalog,
        AppInventoryQueryOptions options)
    {
        var isInstalled = (app.Flags & ApplicationInfoFlags.Installed) != 0;
        var isHidden = TryIsApplicationHidden(policyManager, admin, packageName);
        if (!showAll && !isInstalled && !isHidden) return null;

        var permissionRisk = AppPermissionRiskAnalysis.Safe;
        if (isSystem)
        {
            if (!TryGetPackageIdentity(packageManager, packageName, out var identity)) return null;

            return CreateModel(
                context,
                packageManager,
                app,
                packageName,
                true,
                isHidden,
                isInstalled,
                identity,
                permissionRisk,
                isInternetBlocked: false,
                permissionRiskAvailable: true,
                loadIcon: false,
                includeApkPaths: options.IncludeSystemApkPaths,
                isIsolationEnabled: false);
        }

        var evaluateRisk = catalog is not null && (isInstalled || isHidden);
        var metadata = PackageInventoryMetadata.Read(evaluateRisk,
            () => TryGetPackageInventoryDetails(
                    context,
                    packageManager,
                    packageName,
                    specialAccess,
                    out var identity,
                    out var risk, catalog: catalog)
                ? new PackageInventoryMetadata(identity, risk, true, DateTimeOffset.UtcNow) : null,
            () => TryGetPackageIdentity(packageManager, packageName, out var identity) ? identity : null);
        if (evaluateRisk && !metadata.RiskAvailable || metadata.Identity is null)
            Log.Warn(LogTag,
                $"Keeping app with incomplete inventory details. package={packageName}, installed={isInstalled}, hidden={isHidden}, identityAvailable={metadata.Identity is not null}, riskAvailable={metadata.RiskAvailable}.");

        return CreateModel(
            context,
            packageManager,
            app,
            packageName,
            isSystem,
            isHidden,
            isInstalled,
            metadata.Identity.GetValueOrDefault(),
            metadata.Risk,
            internetBlockedPackages.Contains(packageName),
            metadata.RiskAvailable,
            loadIcon: options.IncludeInlineIcons && metadata.Identity is not null,
            includeApkPaths: true,
            isIsolationEnabled: isHidden || packagesAwaitingHide.Contains(packageName),
            permissionRiskEvaluatedAtUtc: metadata.RiskEvaluatedAtUtc);
    }

    private static AppServiceModel CreateModel(
        Context context,
        PackageManager packageManager,
        ApplicationInfo app,
        string packageName,
        bool isSystem,
        bool isHidden,
        bool isInstalled,
        PackageIdentity packageIdentity,
        AppPermissionRiskAnalysis permissionRisk,
        bool isInternetBlocked,
        bool permissionRiskAvailable,
        bool loadIcon,
        bool includeApkPaths,
        bool isIsolationEnabled,
        DateTimeOffset? permissionRiskEvaluatedAtUtc = null)
    {
        return new AppServiceModel
        {
            PackageName = packageName,
            Label = packageManager.GetApplicationLabel(app),
            VersionCode = packageIdentity.VersionCode,
            SourceDirectory = includeApkPaths ? app.SourceDir : null,
            SplitApks = includeApkPaths ? app.SplitSourceDirs?.ToArray() ?? [] : [],
            IsSystem = isSystem,
            IsHidden = isHidden,
            IsIsolationEnabled = isIsolationEnabled,
            CanLaunch = PackageLaunchability.CanLaunch(
                isInstalled || isHidden,
                new AndroidPackageLaunchQuery(packageManager, packageName)),
            IsInstalled = isInstalled,
            IsInternetBlocked = isInternetBlocked,
            PermissionRiskAvailable = permissionRiskAvailable,
            PermissionRiskLevel = permissionRisk.Level,
            RiskyPermissions = permissionRisk.RiskyPermissions.ToArray(),
            MatchedPermissionRiskRuleIds = permissionRisk.MatchedRuleIds.ToArray(),
            PermissionRiskScore = permissionRisk.Score,
            PermissionRiskRawScore = permissionRisk.RawScore,
            PermissionRiskConfidence = permissionRisk.Confidence,
            PermissionRiskScoreBreakdown = permissionRisk.ScoreBreakdown,
            ManifestPermissions = permissionRisk.ManifestPermissions.ToArray(),
            RuntimePermissions = permissionRisk.RuntimePermissions.ToArray(),
            PermissionRiskFindings = permissionRisk.Findings.ToArray(),
            PermissionRiskUnavailableChecks = permissionRisk.UnavailableChecks.ToArray(),
            PrivacyReport = permissionRisk.PrivacyReport,
            PermissionRiskEvaluatedAtUtc = permissionRiskEvaluatedAtUtc,
            IconPng = loadIcon
                ? AndroidAppIconResolver.TryLoadCachedAppIconPng(
                    context,
                    packageName,
                    packageIdentity,
                    out var cachedIcon)
                    ? cachedIcon
                    : AndroidAppIconWarmupQueue.TryLoadCachedOrQueue(context, packageManager, packageName)
                : null
        };
    }

    private static bool IsCurrentOrInvalidPackage(Context context, string? packageName)
    {
        return string.IsNullOrWhiteSpace(packageName)
               || string.Equals(packageName, context.PackageName, StringComparison.Ordinal);
    }

    private static bool TryIsApplicationHidden(
        DevicePolicyManager? policyManager,
        ComponentName? admin,
        string packageName)
    {
        if (policyManager is null || admin is null) return false;

        try
        {
            return policyManager.IsApplicationHidden(admin, packageName);
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            return false;
        }
    }

    private static ApplicationInfo? TryGetApplicationInfo(
        PackageManager packageManager,
        string packageName,
        PackageInfoFlags flags)
    {
        try
        {
            return packageManager.GetApplicationInfo(packageName, flags);
        }
        catch (Exception exception) when (exception is PackageManager.NameNotFoundException
                                          || AndroidRecoverableException.IsMatch(exception))
        {
            return null;
        }
    }

    private static bool TryGetPackageIdentity(
        PackageManager packageManager,
        string packageName,
        out PackageIdentity identity)
    {
        try
        {
            var packageInfo =
                TryGetPackageInfo(packageManager, packageName, AndroidSystemApi.GetInstalledApplicationFlags())
                ?? packageManager.GetPackageInfo(packageName, 0);
            if (packageInfo is null)
            {
                identity = default;
                return false;
            }

            identity = new PackageIdentity(packageInfo.LongVersionCode);
            return true;
        }
        catch (Exception exception) when (exception is PackageManager.NameNotFoundException
                                          || AndroidRecoverableException.IsMatch(exception))
        {
            identity = default;
            return false;
        }
    }

    private static bool TryGetPackageInventoryDetails(
        Context context,
        PackageManager packageManager,
        string packageName,
        SpecialAccessSnapshot specialAccess,
        out PackageIdentity identity,
        out AppPermissionRiskAnalysis permissionRisk,
        bool? analyzeCode = null,
        CancellationToken cancellationToken = default,
        RiskCatalogPass? catalog = null)
    {
        try
        {
            var packageInfo =
                TryGetPackageInfo(
                    packageManager,
                    packageName,
                    AndroidSystemApi.GetInstalledApplicationFlags()
                    | PackageInfoFlags.Permissions
                    | PackageInfoFlags.Services | PackageInfoFlags.Receivers)
                ?? packageManager.GetPackageInfo(packageName, PackageInfoFlags.Permissions | PackageInfoFlags.Services | PackageInfoFlags.Receivers);
            if (packageInfo is null)
            {
                Log.Warn(LogTag, $"Package inventory details unavailable. package={packageName}, reason=PackageInfoNull.");
                identity = default;
                permissionRisk = AppPermissionRiskAnalysis.Safe;
                return false;
            }

            identity = new PackageIdentity(packageInfo.LongVersionCode);
            var appInfo = packageInfo.ApplicationInfo;
            if (appInfo is null || AndroidWorkProfilePackageClassifier.IsSystemApp(appInfo) || !InstalledHere(context, appInfo))
            {
                permissionRisk = AppPermissionRiskAnalysis.Safe;
                return false;
            }
            var permissions = new PackagePermissionSnapshot(
                packageInfo.RequestedPermissions, packageInfo.RequestedPermissionsFlags);
            if (permissions.Requested.Length > 0 && permissions.Flags.Length == 0)
                Log.Debug(LogTag, $"Runtime permission grant flags unavailable. package={packageName}.");
            else if (permissions.Requested.Length > 0 && permissions.Requested.Length != permissions.Flags.Length)
                Log.Debug(LogTag,
                    $"Runtime permission flag count mismatch. package={packageName}, permissions={permissions.Requested.Length}, flags={permissions.Flags.Length}.");

            var services = packageInfo.Services?.ToArray() ?? [];
            var permissionOps = ReadPermissionAppOpModes(context, appInfo, permissions.Requested);
            var input = new AppPermissionRiskInput(
                permissions.Requested,
                (int)Build.VERSION.SdkInt,
                (int)appInfo.TargetSdkVersion,
                GetForegroundServiceTypes(services),
                GetServicePermissions(services, packageInfo.Receivers),
                permissions.Granted,
                permissions.Denied,
                specialAccess.HasAccessibilityService(packageName, appInfo.Uid),
                specialAccess.HasNotificationListener(packageName),
                IsAppOpAllowed(context, appInfo, SystemAlertWindowOp),
                IsAppOpAllowed(context, appInfo, UsageStatsOp),
                IsAllowedMode(permissionOps.GetValueOrDefault("android.permission.CAMERA")),
                IsAllowedMode(permissionOps.GetValueOrDefault("android.permission.RECORD_AUDIO")),
                IsAllowedMode(permissionOps.GetValueOrDefault("android.permission.ACCESS_FINE_LOCATION")),
                IsAllowedMode(permissionOps.GetValueOrDefault("android.permission.ACCESS_COARSE_LOCATION")),
                ObservedSignals: specialAccess.GetObservedRoles(packageName),
                HasManageExternalStorageAccess: HasManageExternalStorageAccess(context, appInfo),
                CanRequestPackageInstalls: CanRequestPackageInstalls(context, packageManager, appInfo),
                CanScheduleExactAlarms: CanScheduleExactAlarms(context, appInfo),
                IsIgnoringBatteryOptimizations: IsIgnoringBatteryOptimizations(context, packageName),
                ForegroundOnlyPermissions: permissionOps.Where(pair => (int?)pair.Value == AppOpModeForeground).Select(pair => pair.Key),
                UnavailableAppOpPermissions: permissionOps.Where(pair => pair.Value is null).Select(pair => pair.Key),
                IsInputMethodEnabled: specialAccess.InputMethodPackages?.Contains(packageName),
                IsAutofillServiceEnabled: specialAccess.AutofillPackages?.Contains(packageName),
                IsDeviceAdminEnabled: specialAccess.DeviceAdminPackages?.Contains(packageName),
                BlockedAppOpPermissions: permissionOps.Where(pair => pair.Value is AppOpsManagerMode.Ignored or AppOpsManagerMode.Errored).Select(pair => pair.Key),
                HasLegacyExternalStorageAccess: (int)appInfo.TargetSdkVersion <= 29
                    && permissions.Requested.Contains("android.permission.WRITE_EXTERNAL_STORAGE")
                    ? IsAppOpAllowed(context, appInfo, LegacyStorageOp) : null);
            permissionRisk = AppPermissionRiskCatalog.Analyze(input);
            permissionRisk = AddPrivacyEvidence(context, packageManager, packageInfo, appInfo, packageName,
                input, permissions, permissionRisk, analyzeCode, cancellationToken, catalog);
            return true;
        }
        catch (Exception exception) when (exception is PackageManager.NameNotFoundException
                                          || AndroidRecoverableException.IsMatch(exception))
        {
            Log.Warn(
                LogTag,
                $"Package inventory details unavailable. package={packageName}, error={exception.GetType().Name}.");
            identity = default;
            permissionRisk = AppPermissionRiskAnalysis.Safe;
            return false;
        }
    }

    private static string[] GetForegroundServiceTypes(ServiceInfo[] services)
    {
        if (services.Length == 0) return [];

        var types = new HashSet<string>(StringComparer.Ordinal);
        foreach (var service in services)
        {
            var mask = service.ForegroundServiceType;
            AddForegroundServiceType(types, mask, ForegroundService.TypeCamera, "camera");
            AddForegroundServiceType(types, mask, ForegroundService.TypeLocation, "location");
            AddForegroundServiceType(types, mask, ForegroundService.TypeMediaProjection, "mediaProjection");
            AddForegroundServiceType(types, mask, ForegroundService.TypeMicrophone, "microphone");
        }

        return types.ToArray();
    }

    private static void AddForegroundServiceType(
        HashSet<string> types,
        ForegroundService serviceTypes,
        ForegroundService type,
        string name)
    {
        if ((serviceTypes & type) != 0) types.Add(name);
    }

    private static string[] GetServicePermissions(ServiceInfo[] services, IList<ActivityInfo>? receivers)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var componentPermissions = services.Select(service => service.Permission)
            .Concat((receivers ?? []).Select(receiver => receiver.Permission)
                .Where(permission => permission == "android.permission.BIND_DEVICE_ADMIN"));
        foreach (var permission in componentPermissions)
        {
            if (string.IsNullOrWhiteSpace(permission) || !seen.Add(permission)) continue;

            result.Add(permission);
        }

        return result.Count == 0 ? [] : result.ToArray();
    }

    private static SpecialAccessSnapshot ReadSpecialAccessSnapshot(Context context)
    {
        return new SpecialAccessSnapshot(
            ReadEnabledAccessibilityServices(context),
            ReadNotificationListeners(context),
            ReadSecureComponentPackages(context, "default_input_method"),
            ReadSecureComponentPackages(context, "autofill_service"),
            ReadActiveAdminPackages(context),
            ReadDefaultPackage(() => Telephony.Sms.GetDefaultSmsPackage(context)),
            ReadDefaultPackage(() => (context.GetSystemService(Context.TelecomService) as global::Android.Telecom.TelecomManager)?.DefaultDialerPackage),
            ReadSecureComponentPackages(context, "assistant"));
    }

    // Android can return the parent profile's enabled accessibility services to a
    // managed profile. Keep the UID alongside the package to identify the owner.
    private static HashSet<(string Package, int Uid)>? ReadEnabledAccessibilityServices(Context context)
    {
        try
        {
            if (context.GetSystemService(Context.AccessibilityService) is not
                global::Android.Views.Accessibility.AccessibilityManager manager) return null;
            var services = manager.GetEnabledAccessibilityServiceList(
                global::Android.AccessibilityServices.FeedbackFlags.AllMask);
            if (services is null) return null;
            var result = new HashSet<(string Package, int Uid)>();
            foreach (var service in services)
                if (service.ResolveInfo?.ServiceInfo is { PackageName: { } package, ApplicationInfo: { } app })
                    result.Add((package, app.Uid));
            return result;
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception)) { return null; }
    }

    private static HashSet<string>? ReadNotificationListeners(Context context)
    {
        try
        {
            // Android ignores notification listeners running inside a managed profile.
            if (context.GetSystemService(Context.UserService) is not UserManager users || users.IsManagedProfile)
                return null;
            return ReadSecureComponentPackages(context, "enabled_notification_listeners");
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception)) { return null; }
    }

    private static string? ReadDefaultPackage(Func<string?> read)
    {
        try { return read(); }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception)) { return null; }
    }

    private static HashSet<string>? ReadActiveAdminPackages(Context context)
    {
        try
        {
            if (context.GetSystemService(Context.DevicePolicyService) is not DevicePolicyManager manager) return null;
            return manager.ActiveAdmins?.Select(component => component.PackageName).ToHashSet(StringComparer.Ordinal) ?? [];
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            return null;
        }
    }

    private static HashSet<string>? ReadSecureComponentPackages(Context context, string settingName)
    {
        try
        {
            return ParseSecureComponentPackages(Settings.Secure.GetString(context.ContentResolver, settingName));
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            return null;
        }
    }

    private static HashSet<string> ParseSecureComponentPackages(string? value)
    {
        var packages = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(value)) return packages;

        var start = 0;
        while (start < value.Length)
        {
            var end = value.IndexOf(':', start);
            if (end < 0) end = value.Length;

            var slash = value.IndexOf('/', start, end - start);
            if (slash > start) packages.Add(value[start..slash]);

            start = end + 1;
        }

        return packages;
    }

    private static bool? IsAppOpAllowed(Context context, ApplicationInfo? appInfo, string op)
    {
        return IsAppOpAllowedOrUnknown(context, appInfo, op);
    }

    private static bool? HasManageExternalStorageAccess(Context context, ApplicationInfo? appInfo)
    {
        var packageName = appInfo?.PackageName;
        if (packageName is null || packageName != context.PackageName)
            return IsAppOpAllowed(context, appInfo, ManageExternalStorageOp);
        
        try
        {
            return !OperatingSystem.IsAndroidVersionAtLeast(30)
                   || global::Android.OS.Environment.IsExternalStorageManager;
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            Log.Debug(
                LogTag,
                $"All-files access check failed. package={packageName}, error={exception.GetType().Name}.");
            return null;
        }
    }

    private static bool? CanRequestPackageInstalls(
        Context context,
        PackageManager packageManager,
        ApplicationInfo? appInfo)
    {
        var packageName = appInfo?.PackageName;
        if (packageName is null || packageName != context.PackageName)
            return IsAppOpAllowed(context, appInfo, RequestInstallPackagesOp);
        
        try
        {
            return packageManager.CanRequestPackageInstalls();
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            Log.Debug(
                LogTag,
                $"Package install access check failed. package={packageName}, error={exception.GetType().Name}.");
            return null;
        }
    }

    private static bool? CanScheduleExactAlarms(Context context, ApplicationInfo? appInfo)
    {
        var packageName = appInfo?.PackageName;
        if (packageName is null || packageName != context.PackageName)
            return IsAppOpAllowed(context, appInfo, ScheduleExactAlarmOp);
        try
        {
            return (context.GetSystemService(Context.AlarmService) as AlarmManager)?.CanScheduleExactAlarms();
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            Log.Debug(
                LogTag,
                $"Exact alarm access check failed. package={packageName}, error={exception.GetType().Name}.");
            return null;
        }
    }

    private static bool? IsIgnoringBatteryOptimizations(Context context, string packageName)
    {
        if (string.IsNullOrWhiteSpace(packageName)) return null;

        try
        {
            return AndroidSystemApi.GetPowerManager(context)?.IsIgnoringBatteryOptimizations(packageName);
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            Log.Debug(
                LogTag,
                $"Battery optimization check failed. package={packageName}, error={exception.GetType().Name}.");
            return null;
        }
    }

    private static bool? IsAppOpAllowedOrUnknown(Context context, ApplicationInfo? appInfo, string op)
        => IsAllowedMode(ReadAppOpMode(context, appInfo, op));

    private static Dictionary<string, AppOpsManagerMode?> ReadPermissionAppOpModes(
        Context context, ApplicationInfo? appInfo, IEnumerable<string>? permissions)
    {
        var result = new Dictionary<string, AppOpsManagerMode?>(StringComparer.Ordinal);
        foreach (var permission in permissions ?? [])
        {
            if (string.IsNullOrWhiteSpace(permission)) continue;
            try
            {
                if (AppOpsManager.PermissionToOp(permission) is { } op)
                    result[permission] = ReadAppOpMode(context, appInfo, op);
            }
            catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
            {
                result[permission] = null;
            }
        }
        return result;
    }

    private static bool? IsAllowedMode(AppOpsManagerMode? mode) => mode switch
    {
        AppOpsManagerMode.Allowed => true,
        AppOpsManagerMode.Ignored or AppOpsManagerMode.Errored => false,
        _ => null
    };

    private static AppOpsManagerMode? ReadAppOpMode(Context context, ApplicationInfo? appInfo, string op)
    {
        if (appInfo is null)
        {
            Log.Debug(LogTag, $"AppOps check skipped because ApplicationInfo is unavailable. op={op}.");
            return null;
        }

        try
        {
            if (context.GetSystemService(Context.AppOpsService) is not AppOpsManager appOpsManager)
            {
                Log.Debug(LogTag, $"AppOps service unavailable. op={op}.");
                return null;
            }

            if (appInfo.PackageName is not { Length: > 0 } packageName)
            {
                Log.Debug(LogTag, $"AppOps check skipped because package name is unavailable. op={op}.");
                return null;
            }

            // The translated check collapses MODE_FOREGROUND into an allow/deny answer.
            if (OperatingSystem.IsAndroidVersionAtLeast(36))
                return appOpsManager.CheckOpRawNoThrow(op, appInfo.Uid, packageName, null);
#pragma warning disable CS0618 // Raw API for supported Android 12–15 devices.
            return appOpsManager.UnsafeCheckOpRawNoThrow(op, appInfo.Uid, packageName);
#pragma warning restore CS0618
        }
        catch (Exception exception) when (exception is Java.Lang.SecurityException
                                          || AndroidRecoverableException.IsMatch(exception))
        {
            Log.Debug(
                LogTag,
                $"AppOps check failed. package={appInfo.PackageName ?? "<null>"}, op={op}, error={exception.GetType().Name}.");
            return null;
        }
    }

    private static PackageInfo? TryGetPackageInfo(
        PackageManager packageManager,
        string packageName,
        PackageInfoFlags flags)
    {
        try
        {
            return packageManager.GetPackageInfo(packageName, flags);
        }
        catch (Exception exception) when (exception is PackageManager.NameNotFoundException
                                          || AndroidRecoverableException.IsMatch(exception))
        {
            return null;
        }
    }

    private sealed class AndroidPackageLaunchQuery(PackageManager packageManager, string packageName)
        : IPackageLaunchQuery
    {
        private const PackageInfoFlags HiddenActivityFlags =
            PackageInfoFlags.MatchDisabledComponents | PackageInfoFlags.MatchUninstalledPackages;

        public bool HasDirectLaunchIntent()
        {
            return packageManager.GetLaunchIntentForPackage(packageName) is not null;
        }

        public bool HasInfoActivity()
        {
            return HasMainActivity(Intent.CategoryInfo);
        }

        public bool HasLauncherActivity()
        {
            return HasMainActivity(Intent.CategoryLauncher);
        }

        private bool HasMainActivity(string category)
        {
            try
            {
                var intent = new Intent(Intent.ActionMain);
                intent.AddCategory(category);
                intent.SetPackage(packageName);
                return packageManager.QueryIntentActivities(intent, HiddenActivityFlags)
                    .Any(match => string.Equals(
                        match.ActivityInfo?.PackageName,
                        packageName,
                        StringComparison.Ordinal));
            }
            catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
            {
                Log.Debug(
                    LogTag,
                    $"Could not query hidden package launch activity. package={packageName}, category={category}, error={exception.GetType().Name}.");
                return false;
            }
        }
    }

    private sealed record SpecialAccessSnapshot(
        HashSet<(string Package, int Uid)>? AccessibilityServicePackages,
        HashSet<string>? NotificationListenerPackages,
        HashSet<string>? InputMethodPackages = null,
        HashSet<string>? AutofillPackages = null,
        HashSet<string>? DeviceAdminPackages = null,
        string? DefaultSmsPackage = null,
        string? DefaultDialerPackage = null,
        HashSet<string>? AssistantPackages = null)
    {
        public static SpecialAccessSnapshot Empty { get; } = new(
            new HashSet<(string Package, int Uid)>(),
            new HashSet<string>(StringComparer.Ordinal));

        public bool? HasAccessibilityService(string packageName, int uid)
        {
            return AccessibilityServicePackages?.Contains((packageName, uid));
        }

        public bool? HasNotificationListener(string packageName)
        {
            return NotificationListenerPackages?.Contains(packageName);
        }

        public IEnumerable<string> GetObservedRoles(string packageName)
        {
            if (DefaultSmsPackage == packageName) yield return "android.observed.DefaultSmsRole";
            if (DefaultDialerPackage == packageName) yield return "android.observed.DefaultDialerRole";
            if (AssistantPackages?.Contains(packageName) == true) yield return "android.observed.AssistantRole";
        }
    }
}

public sealed record AppInventoryQueryOptions(
    bool IncludeInlineIcons,
    bool IncludeSystemApkPaths)
{
    public static AppInventoryQueryOptions Full { get; } = new(true, true);

    public static AppInventoryQueryOptions WorkList { get; } = new(false, false);
    internal bool CheckCodeInProfile { get; init; }
}
