using Agnosia.Models;
using Android.Content.PM;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Dashboard;

internal sealed class AndroidDashboardReader(AndroidActivityCommandGateway commandRunner)
{
    private const string LogTag = "AgnosiaProfileDetection";

    public async Task<DashboardSnapshot> LoadDashboardAsync(CancellationToken cancellationToken)
    {
        var profileSnapshot = await LoadDashboardProfileAsync(cancellationToken).ConfigureAwait(false);
        var inventory = await LoadAppInventoryAsync(profileSnapshot, cancellationToken).ConfigureAwait(false);
        return profileSnapshot with
        {
            PersonalApps = inventory.PersonalApps,
            WorkApps = inventory.WorkApps
        };
    }

    public async Task<DashboardSnapshot> LoadDashboardProfileAsync(CancellationToken cancellationToken)
    {
        var activity = commandRunner.CurrentActivity;
        AgnosiaRuntime.Initialize(activity);

        var (isSupported, appSettingsSnapshot, hadConfiguredWorkProfile, workProfileDiagnostics, localVersionCode) = await ReadDashboardProfileLocalStateAsync(activity, cancellationToken).ConfigureAwait(false);
        if (!isSupported) return DashboardSnapshot.Unsupported;

        if (ProviderTransportOptions.Enabled && MainActivity.CanPrepareCommandAccess)
        {
            var access = ServiceRegistry.GetRequiredService<CommandAccessCoordinator>();
            access.AllowForegroundRefresh();
            await access.PrepareInForegroundAsync(cancellationToken).ConfigureAwait(false);
        }

        var settings = appSettingsSnapshot ?? AppSettingsSnapshot.Default;
        if (AgnosiaUtilities.HasPendingDirectProfileSetup())
            return new DashboardSnapshot(true, false, AndroidProvisioningCoordinator.IsProvisioningInProgress,
                false, WorkProfileStateKind.Unavailable, WorkProfileRecoveryKind.DeleteWorkProfile,
                "directProvisioning=pending; retry root setup to complete policies and authentication",
                [], [], settings);
        var profileDiagnostics = workProfileDiagnostics
                                 ?? throw new InvalidOperationException("Profile diagnostics were not loaded.");
        var ownerCheck = await ReadWorkProfileOwnerCheckAsync(
                profileDiagnostics,
                cancellationToken)
            .ConfigureAwait(false);
        var statusMessage = string.Empty;
        if (ownerCheck.Kind == WorkProfileOwnerCheckKind.Unreachable)
            throw new InvalidOperationException("Рабочий профиль временно не ответил на запрос состояния.");

        if (hadConfiguredWorkProfile && ShouldUpdateWorkProfileApp(localVersionCode, ownerCheck))
        {
            Log.Info(
                LogTag,
                $"Work profile Agnosia version mismatch; starting update. ownerCheck={ownerCheck.DiagnosticReason}; workVersionCode={ownerCheck.AppVersionCode}; localVersionCode={localVersionCode}.");
            AndroidQueryCache.Shared.ClearOwnerCheck();
            var updateResult = await AndroidProfileCommandGateway.UpdateAgnosiaInWorkProfileAsync(
                    commandRunner,
                    cancellationToken)
                .ConfigureAwait(false);
            AndroidQueryCache.Shared.ClearOwnerCheck();
            if (updateResult.Succeeded && ProviderTransportOptions.Enabled)
            {
                var access = ServiceRegistry.GetRequiredService<CommandAccessCoordinator>();
                access.NotifyWorkProfileAppUpdated();
                await access.PrepareInForegroundAsync(cancellationToken).ConfigureAwait(false);
            }
            ownerCheck = updateResult.Succeeded
                ? await ReadWorkProfileOwnerCheckAsync(profileDiagnostics, cancellationToken).ConfigureAwait(false)
                : ownerCheck with { Kind = WorkProfileOwnerCheckKind.VersionUpdateFailed, DiagnosticReason = $"profileUpdate=failed; message={updateResult.Message}; previous={ownerCheck.DiagnosticReason}" };

            if (updateResult.Succeeded && ShouldUpdateWorkProfileApp(localVersionCode, ownerCheck))
                ownerCheck = ownerCheck with { Kind = WorkProfileOwnerCheckKind.VersionUpdateFailed, DiagnosticReason = $"profileUpdate=stillMismatch; previous={ownerCheck.DiagnosticReason}" };

            statusMessage = ownerCheck.Kind == WorkProfileOwnerCheckKind.VersionUpdateFailed
                ? "WorkProfileUpdateFailed"
                : "WorkProfileUpdated";
        }

        var workProfileState = ResolveWorkProfileState(
            hadConfiguredWorkProfile,
            profileDiagnostics,
            ownerCheck);
        SynchronizeStorageWithResolvedState(workProfileState);

        var workProfileAvailable = workProfileState == WorkProfileStateKind.Available;
        var settingsSynchronized = false;
        if (workProfileAvailable)
        {
            var syncResult = await ServiceRegistry.GetRequiredService<SettingsManager>()
                .RetryPendingAsync(cancellationToken).ConfigureAwait(false);
            settingsSynchronized = syncResult.Succeeded;
            if (!syncResult.Succeeded) statusMessage = syncResult.Message;
        }
        var hasSetup = workProfileState == WorkProfileStateKind.Available
                       || workProfileState == WorkProfileStateKind.Unavailable;
        var recoveryKind = ResolveWorkProfileRecoveryKind(workProfileState, profileDiagnostics, ownerCheck);
        var diagnosticReason = BuildDiagnosticReason(workProfileState, profileDiagnostics, ownerCheck);

        Log.Info(
            LogTag,
            $"Work profile check. state={workProfileState}; {profileDiagnostics.ToLogString()}; " +
            $"ownerCheck={ownerCheck.Kind}; {ownerCheck.DiagnosticReason}.");
        if (recoveryKind != WorkProfileRecoveryKind.None)
            Log.Warn(LogTag, $"Work profile must be recreated. reason={diagnosticReason}.");

        return new DashboardSnapshot(
            true,
            hasSetup,
            false,
            workProfileAvailable,
            workProfileState,
            recoveryKind,
            diagnosticReason,
            [],
            [],
            settings,
            statusMessage)
        {
            WorkProfileSettingsSynchronized = settingsSynchronized
        };
    }

    public async Task<DashboardAppInventorySnapshot> LoadAppInventoryAsync(
        DashboardSnapshot profileSnapshot,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!profileSnapshot.IsSupported || !profileSnapshot.HasSetup) return DashboardAppInventorySnapshot.Empty;

        var showAllApps = profileSnapshot.Settings.ShowAllApps;
        var widgetSerial = profileSnapshot.WorkProfileAvailable ? Widgets.WidgetProfile.StoredSerial : -1;
        var personalAppsTask = QueryAppsAsync(ProfileKind.Personal, showAllApps, cancellationToken);
        var workAppsTask = profileSnapshot.WorkProfileAvailable
            ? QueryAppsAsync(ProfileKind.Work, showAllApps, cancellationToken)
            : Task.FromResult(AppQueryResult.Empty);

        await Task.WhenAll(personalAppsTask, workAppsTask).ConfigureAwait(false);

        var personalAppsQuery = await personalAppsTask.ConfigureAwait(false);
        var workAppsQuery = await workAppsTask.ConfigureAwait(false);
        if (widgetSerial >= 0) Widgets.AppWidgetCatalog.OnInventory(widgetSerial, workAppsQuery.Apps);
        var interactionPackages = workAppsQuery.InteractionPackages.ToHashSet(StringComparer.Ordinal);

        return new DashboardAppInventorySnapshot(
            MapApps(personalAppsQuery.Apps, ProfileKind.Personal, interactionPackages),
            MapApps(workAppsQuery.Apps, ProfileKind.Work, interactionPackages));
    }

    public Task<byte[]?> LoadAppIconAsync(AppSnapshot app, CancellationToken cancellationToken)
    {
        return AndroidProfileCommandGateway.LoadAppIconAsync(commandRunner, app, cancellationToken);
    }

    public Task<IReadOnlyDictionary<AppItemKey, byte[]?>> LoadAppIconsAsync(
        IReadOnlyList<AppSnapshot> apps,
        CancellationToken cancellationToken)
    {
        return AndroidProfileCommandGateway.LoadAppIconsAsync(commandRunner, apps, cancellationToken);
    }

    public async Task<IReadOnlyList<AppLogEntry>> LoadRecentLogsAsync(CancellationToken cancellationToken)
    {
        var activity = commandRunner.CurrentActivity;
        AgnosiaRuntime.Initialize(activity);

        var (loggingEnabled, appLogEntries, profileDiagnostics) = await ReadRecentLogLocalStateAsync(activity, cancellationToken).ConfigureAwait(false);
        if (!loggingEnabled) return [];

        var logs = appLogEntries.ToList();
        if (CanAttemptWorkProfileOwnerCheck(profileDiagnostics)
            && (await AndroidProfileCommandGateway.CheckWorkProfileOwnerAsync(commandRunner, cancellationToken)
                .ConfigureAwait(false)).Kind == WorkProfileOwnerCheckKind.AppIsProfileOwner)
            logs.AddRange(await AndroidProfileCommandGateway.QueryWorkLogsAsync(commandRunner, cancellationToken)
                .ConfigureAwait(false));

        if (logs.Count == 0) return [];

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var mergedLogs = new List<AppLogEntry>(logs.Count);
        mergedLogs.AddRange(logs.OrderBy(log => log.Timestamp)
            .ThenBy(log => log.Id, StringComparer.Ordinal)
            .Where(entry => seenIds.Add(entry.Id)));

        return mergedLogs;
    }

    public async Task<OperationResult> ClearRecentLogsAsync(CancellationToken cancellationToken)
    {
        var activity = commandRunner.CurrentActivity;
        AgnosiaRuntime.Initialize(activity);
        cancellationToken.ThrowIfCancellationRequested();
        AndroidAppLogArchive.Clear(activity, throwOnFailure: true);
        var diagnostics = AndroidWorkProfileDiagnosticsReader.Read(activity);
        if (!diagnostics.ManagedProfileExists) return OperationResult.Success(string.Empty);
        if (!CanAttemptWorkProfileOwnerCheck(diagnostics))
            return OperationResult.Failure("Очищен только личный журнал. Повторите очистку, когда рабочий профиль будет доступен.");

        var envelope = new AndroidCommandEnvelope(Guid.NewGuid(), AndroidCommandKind.ClearLogs,
            AndroidCommandTargetProfile.Work, AndroidCommandInteractivity.NonInteractive,
            AndroidCommandPriority.UserBlocking, TimeSpan.FromSeconds(30), null);
        var result = await ServiceRegistry.GetRequiredService<AndroidCommandCenter>()
            .ExecuteAsync(envelope, cancellationToken).ConfigureAwait(false);
        return result.Succeeded ? OperationResult.Success(string.Empty)
            : OperationResult.Failure("Журнал личного профиля очищен, но рабочий профиль не подтвердил очистку. Повторите попытку.");
    }

    private static Task<DashboardProfileLocalState> ReadDashboardProfileLocalStateAsync(
        Activity activity,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var packageManager = activity.PackageManager;
            var isSupported =
                packageManager?.HasSystemFeature(PackageManager.FeatureDeviceAdmin) == true &&
                packageManager.HasSystemFeature(PackageManager.FeatureManagedUsers);

            if (!isSupported) return new DashboardProfileLocalState(false, null, false, null, 0);

            var storage = ServiceRegistry.GetRequiredService<LocalStorageManager>();
            return new DashboardProfileLocalState(
                true,
                AndroidSettingsStore.LoadSnapshot(storage),
                HasConfiguredWorkProfileSignal(storage),
                AndroidWorkProfileDiagnosticsReader.Read(activity),
                GetLocalVersionCode(packageManager, activity.PackageName));
        }, cancellationToken);
    }

    private static Task<RecentLogLocalState> ReadRecentLogLocalStateAsync(
        Activity activity,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var loggingEnabled = ServiceRegistry.GetRequiredService<LocalStorageManager>().GetBoolean(StorageKeys.LoggingEnabled, true);
            if (!loggingEnabled)
                return new RecentLogLocalState(false, [], CreateEmptyWorkProfileDiagnostics());

            return new RecentLogLocalState(
                true,
                AndroidAppLogArchive.Load(activity),
                AndroidWorkProfileDiagnosticsReader.Read(activity));
        }, cancellationToken);
    }

    private async Task<AppQueryResult> QueryAppsAsync(
        ProfileKind profile,
        bool showAll,
        CancellationToken cancellationToken)
    {
        var payload = await AndroidProfileCommandGateway.QueryAppsAsync(
            commandRunner,
            profile,
            showAll,
            cancellationToken).ConfigureAwait(false);

        if (payload is null)
            throw new InvalidOperationException(profile == ProfileKind.Work
                ? "Не удалось получить список приложений рабочего профиля. Повторите обновление."
                : "Не удалось получить список приложений личного профиля. Повторите обновление.");
        return new AppQueryResult(payload.Apps, payload.InteractionPackages);
    }

    private async Task<WorkProfileOwnerCheckResult> ReadWorkProfileOwnerCheckAsync(
        WorkProfileDiagnostics profileDiagnostics,
        CancellationToken cancellationToken)
    {
        return CanAttemptWorkProfileOwnerCheck(profileDiagnostics)
            ? await AndroidProfileCommandGateway.CheckWorkProfileOwnerAsync(commandRunner, cancellationToken)
                .ConfigureAwait(false)
            : new WorkProfileOwnerCheckResult(
                WorkProfileOwnerCheckKind.TargetUnavailable,
                "crossProfileTarget=missing");
    }

    private static bool CanAttemptWorkProfileOwnerCheck(WorkProfileDiagnostics profileDiagnostics)
    {
        return profileDiagnostics.CommandTargetResolvable
               && profileDiagnostics.QuietModeEnabled != true;
    }

    private static WorkProfileStateKind ResolveWorkProfileState(
        bool hadConfiguredWorkProfile,
        WorkProfileDiagnostics profileDiagnostics,
        WorkProfileOwnerCheckResult ownerCheck)
    {
        if (ownerCheck.Kind == WorkProfileOwnerCheckKind.AppIsProfileOwner)
            return WorkProfileStateKind.Available;

        if (hadConfiguredWorkProfile || HasAnyWorkProfileSignal(profileDiagnostics, ownerCheck))
            return WorkProfileStateKind.Unavailable;

        return WorkProfileStateKind.NoWorkProfile;
    }

    private static WorkProfileRecoveryKind ResolveWorkProfileRecoveryKind(
        WorkProfileStateKind workProfileState,
        WorkProfileDiagnostics profileDiagnostics,
        WorkProfileOwnerCheckResult ownerCheck)
    {
        if (workProfileState != WorkProfileStateKind.Unavailable)
            return WorkProfileRecoveryKind.None;

        if (IsProbablyDeletedManagedProfile(profileDiagnostics))
            return WorkProfileRecoveryKind.ProbablyDeletedRestartOnboarding;

        if (IsForeignManagedProfile(profileDiagnostics, ownerCheck))
            return WorkProfileRecoveryKind.DeleteWorkProfile;

        return ownerCheck.Kind switch
        {
            WorkProfileOwnerCheckKind.VersionUpdateFailed => WorkProfileRecoveryKind.UpdateFailedDeleteWorkProfile,
            WorkProfileOwnerCheckKind.AppInstalledButNotOwner => WorkProfileRecoveryKind.DeleteWorkProfile,
            _ => WorkProfileRecoveryKind.None
        };
    }

    private static bool IsProbablyDeletedManagedProfile(WorkProfileDiagnostics profileDiagnostics)
    {
        return !profileDiagnostics.ManagedProfileExists
               && profileDiagnostics.ManagedProfileUserSerial is not null
               && !profileDiagnostics.CommandTargetResolvable;
    }

    private static bool IsForeignManagedProfile(
        WorkProfileDiagnostics profileDiagnostics,
        WorkProfileOwnerCheckResult ownerCheck)
    {
        return profileDiagnostics.ManagedProfileExists
               && profileDiagnostics.UserRunning == true
               && profileDiagnostics.QuietModeEnabled != true
               && !profileDiagnostics.CommandTargetResolvable
               && ownerCheck.Kind == WorkProfileOwnerCheckKind.TargetUnavailable;
    }

    private static bool ShouldUpdateWorkProfileApp(long localVersionCode, WorkProfileOwnerCheckResult ownerCheck)
    {
        if (ownerCheck.Kind != WorkProfileOwnerCheckKind.AppIsProfileOwner)
            return false;

        return localVersionCode > 0 && ownerCheck.AppVersionCode > 0 && ownerCheck.AppVersionCode != localVersionCode;
    }

    private static long GetLocalVersionCode(PackageManager? packageManager, string? packageName)
    {
        if (packageManager is null || string.IsNullOrWhiteSpace(packageName)) return 0;

        try
        {
            return packageManager.GetPackageInfo(packageName, PackageInfoFlags.MatchAll)?.LongVersionCode ?? 0;
        }
        catch (Exception exception) when (exception is PackageManager.NameNotFoundException
                                          || AndroidRecoverableException.IsMatch(exception))
        {
            return 0;
        }
    }

    private static bool HasConfiguredWorkProfileSignal(LocalStorageManager storage)
    {
        return storage.GetBoolean(StorageKeys.HasSetup)
               || storage.GetBoolean(StorageKeys.OnboardingCompleted)
               || storage.GetBoolean(StorageKeys.IsSettingUp)
               || storage.GetLong(StorageKeys.ManagedProfileProvisionedAtUtc) > 0
               || !string.IsNullOrWhiteSpace(AuthenticationUtility.GetExistingKey());
    }

    private static bool HasAnyWorkProfileSignal(
        WorkProfileDiagnostics profileDiagnostics,
        WorkProfileOwnerCheckResult ownerCheck)
    {
        return profileDiagnostics.ManagedProfileExists
               || profileDiagnostics.CommandTargetResolvable
               || ownerCheck.Kind is WorkProfileOwnerCheckKind.AuthenticationKeyMissing
                   or WorkProfileOwnerCheckKind.Unreachable
                   or WorkProfileOwnerCheckKind.VersionUpdateFailed
                   or WorkProfileOwnerCheckKind.AppInstalledButNotOwner;
    }

    private static void SynchronizeStorageWithResolvedState(WorkProfileStateKind workProfileState)
    {
        // Dashboard polling must not erase the key or journal while root setup is in progress or resumable.
        if (AndroidProvisioningCoordinator.IsProvisioningInProgress || AgnosiaUtilities.HasPendingDirectProfileSetup()) return;
        switch (workProfileState)
        {
            case WorkProfileStateKind.Available:
                AgnosiaUtilities.MarkWorkProfileReady();
                break;
            case WorkProfileStateKind.Unavailable:
                AgnosiaUtilities.MarkWorkProfileResetRequired();
                break;
            case WorkProfileStateKind.NoWorkProfile:
                AgnosiaUtilities.ClearWorkProfileConfiguredState();
                break;
        }
    }

    private static string BuildDiagnosticReason(
        WorkProfileStateKind state,
        WorkProfileDiagnostics profileDiagnostics,
        WorkProfileOwnerCheckResult ownerCheck)
    {
        return $"state={state}; {profileDiagnostics.ToLogString()}; " +
               $"ownerCheck={ownerCheck.Kind}; {ownerCheck.DiagnosticReason}";
    }

    private static WorkProfileDiagnostics CreateEmptyWorkProfileDiagnostics()
    {
        return new WorkProfileDiagnostics(
            false,
            null,
            null,
            null,
            false,
            null,
            null,
            null,
            0,
            "notRead");
    }

    private static AppSnapshot[] MapApps(
        IReadOnlyList<AppServiceModel> apps,
        ProfileKind profile,
        HashSet<string> interactionPackages)
    {
        var mappedApps = new AppSnapshot[apps.Count];
        for (var index = 0; index < apps.Count; index++)
        {
            var app = apps[index];
            mappedApps[index] = new AppSnapshot(
                app.PackageName,
                app.Label,
                app.SourceDirectory,
                app.SplitApks,
                profile,
                app.IsSystem,
                app.IsHidden,
                app.CanLaunch,
                app.IsInstalled,
                profile == ProfileKind.Work && interactionPackages.Contains(app.PackageName),
                app.IconPng,
                app.PermissionRiskLevel,
                app.RiskyPermissions,
                app.MatchedPermissionRiskRuleIds,
                app.PermissionRiskScore,
                app.PermissionRiskRawScore,
                app.PermissionRiskConfidence,
                app.PermissionRiskScoreBreakdown,
                app.ManifestPermissions,
                app.RuntimePermissions,
                app.PermissionRiskAvailable,
                app.IsInternetBlocked,
                app.IsIsolationEnabled,
                app.PermissionRiskFindings,
                app.PermissionRiskEvaluatedAtUtc,
                app.PermissionRiskUnavailableChecks,
                app.PrivacyReport);
        }

        return mappedApps;
    }

    private sealed record AppQueryResult(
        IReadOnlyList<AppServiceModel> Apps,
        IReadOnlyList<string> InteractionPackages)
    {
        public static AppQueryResult Empty { get; } = new([], []);
    }

    private sealed record DashboardProfileLocalState(
        bool IsSupported,
        AppSettingsSnapshot? Settings,
        bool HadConfiguredWorkProfile,
        WorkProfileDiagnostics? ProfileDiagnostics,
        long LocalVersionCode);

    private sealed record RecentLogLocalState(
        bool LoggingEnabled,
        IReadOnlyList<AppLogEntry> Logs,
        WorkProfileDiagnostics ProfileDiagnostics);
}
