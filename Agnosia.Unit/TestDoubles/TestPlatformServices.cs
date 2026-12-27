using Agnosia.Models;
using Agnosia.Platform;
using Agnosia.Services;
using Agnosia.Unit.TestSupport;
using Agnosia.ViewModels;
using Avalonia.Threading;

namespace Agnosia.Unit.TestDoubles;

public sealed class TestPlatformServices :
    IDashboardPlatformService,
    IPlatformEventLogReader,
    IPermissionPlatformService,
    IOnboardingPlatformService,
    IAppCommandService,
    ISettingsPlatformService,
    IModulePlatformService
{
    public DashboardSnapshot DashboardProfile { get; set; } = DashboardSnapshot.Unsupported;

    public DashboardAppInventorySnapshot AppInventory { get; set; } = DashboardAppInventorySnapshot.Empty;

    public IReadOnlyList<AppLogEntry> RecentLogs { get; set; } = [];

    public Func<Task<OperationResult>>? ClearLogsHandler { get; set; }
    public Func<Task<IReadOnlyList<AppLogEntry>>>? LoadLogsHandler { get; set; }

    public Task<OperationResult> ClearRecentLogsAsync(CancellationToken cancellationToken = default)
    {
        if (ClearLogsHandler is not null) return ClearLogsHandler();
        RecentLogs = [];
        return Task.FromResult(OperationResult.Success(string.Empty));
    }

    public IReadOnlyList<PermissionSnapshot> Permissions { get; set; } = [];

    public IReadOnlyList<AppPermissionSnapshot> AppPermissions { get; set; } = [];
    public Func<AppSnapshot, CancellationToken, Task<IReadOnlyList<AppPermissionSnapshot>>>? LoadAppPermissionsHandler { get; set; }
    public Func<AppSnapshot, string, bool, CancellationToken, Task<OperationResult>>? SetAppPermissionHandler { get; set; }
    public Func<AppSnapshot, string, CancellationToken, Task<OperationResult>>? RevokeAppPermissionHandler { get; set; }

    public Task<IReadOnlyList<AppPermissionSnapshot>> LoadAppPermissionsAsync(AppSnapshot app, CancellationToken cancellationToken = default) =>
        LoadAppPermissionsHandler?.Invoke(app, cancellationToken) ?? Task.FromResult(AppPermissions);

    public Task<OperationResult> SetAppPermissionDeniedAsync(AppSnapshot app, string permission, bool denied, CancellationToken cancellationToken = default) =>
        SetAppPermissionHandler?.Invoke(app, permission, denied, cancellationToken) ?? Task.FromResult(DefaultOperationResult);

    public Task<OperationResult> RevokeAppPermissionAsync(AppSnapshot app, string permission, CancellationToken cancellationToken = default) =>
        RevokeAppPermissionHandler?.Invoke(app, permission, cancellationToken) ?? Task.FromResult(DefaultOperationResult);

    public IReadOnlyList<AgnosiaModuleSnapshot> Modules { get; set; } =
        [AgnosiaModuleSnapshot.FileShuttleUnavailable];

    public bool OnboardingCompleted { get; set; } = true;

    public bool SupportsOfflineProvisioning { get; init; } = true;

    public OperationResult DefaultOperationResult { get; set; } = OperationResult.Success("Ok");

    public Func<DashboardSnapshot, CancellationToken, Task<DashboardAppInventorySnapshot>>? LoadAppInventoryHandler
    {
        get;
        set;
    }

    public Func<IReadOnlyList<AppSnapshot>, CancellationToken, Task<IReadOnlyDictionary<AppItemKey, byte[]?>>>?
        LoadAppIconsHandler { get; set; }

    public Func<PermissionKind, CancellationToken, Task<OperationResult>>? RequestPermissionHandler { get; set; }

    public Func<CancellationToken, Task<IReadOnlyList<PermissionSnapshot>>>? LoadPermissionsHandler { get; set; }

    public Func<AppSnapshot, CancellationToken, Task<OperationResult>>? CloneHandler { get; set; }

    public Func<AppSnapshot, CancellationToken, Task<OperationResult>>? VerifyWorkCopyHandler { get; set; }

    public Func<AppSnapshot, CancellationToken, Task<OperationResult>>? UninstallHandler { get; set; }

    public Func<AppSnapshot, bool, CancellationToken, Task<OperationResult>>? SetFrozenHandler { get; set; }

    public Func<AppSnapshot, CancellationToken, Task<OperationResult>>? ForceFreezeHandler { get; set; }

    public Func<AppSnapshot, CancellationToken, Task<OperationResult>>? CreateShortcutHandler { get; set; }

    public Func<AppSnapshot, CancellationToken, Task<OperationResult>>? LaunchHandler { get; set; }

    public Func<AppSnapshot, bool, CancellationToken, Task<OperationResult>>? SetLockdownInternetAccessHandler { get; set; }

    public int DashboardProfileLoadCount { get; private set; }

    public int AppInventoryLoadCount { get; private set; }

    public int PermissionLoadCount { get; private set; }

    public int RequestPermissionCallCount { get; private set; }

    public int CompleteOnboardingCallCount { get; private set; }

    public int StartProvisioningCallCount { get; private set; }

    public int StartOfflineProvisioningCallCount { get; private set; }

    public int StartDirectProvisioningCallCount { get; private set; }

    public Func<Task<OperationResult>>? DirectProvisioningHandler { get; set; }

    public int OpenWorkProfileSettingsCallCount { get; private set; }

    public List<AppSnapshot> CloneRequests { get; } = [];
    public int CloneForMoveCount { get; private set; }

    public List<AppSnapshot> VerifyWorkCopyRequests { get; } = [];

    public List<AppSnapshot> UninstallRequests { get; } = [];

    public List<string> AppCommandCalls { get; } = [];

    public List<AppSnapshot> CreateShortcutRequests { get; } = [];

    public List<AppSnapshot> LaunchRequests { get; } = [];

    public List<(AppSnapshot App, bool Blocked)> SetLockdownInternetAccessRequests { get; } = [];

    public List<IReadOnlyList<AppSnapshot>> AppIconLoadRequests { get; } = [];

    public List<PermissionKind> PermissionRequests { get; } = [];

    public List<ProfileKind> AppDetailsSettingsRequests { get; } = [];

    public Func<ProfileKind, CancellationToken, Task<OperationResult>>? OpenAppDetailsSettingsHandler { get; set; }

    public List<AppSettingsSnapshot> SavedSettings { get; } = [];

    public Func<AppSettingsSnapshot, CancellationToken, Task<OperationResult>>? SaveSettingsHandler { get; set; }

    public OperationResult? SettingsSyncResult { get; set; }
    public int OpenDocumentsUiRequests { get; private set; }
    public int PinFileShuttleShortcutRequests { get; private set; }
    public int ModuleLoadCount { get; private set; }
    public Func<CancellationToken, Task<IReadOnlyList<AgnosiaModuleSnapshot>>>? LoadModulesHandler { get; set; }
    public List<(AgnosiaModuleKind Module, bool Enabled)> SetModuleEnabledRequests { get; } = [];
    public Func<AgnosiaModuleKind, bool, CancellationToken, Task<OperationResult>>? SetModuleEnabledHandler { get; set; }

    public Task<DashboardSnapshot> LoadDashboardProfileAsync(CancellationToken cancellationToken = default)
    {
        DashboardProfileLoadCount++;

        return Task.FromResult(DashboardProfile);
    }

    public List<(string PackageName, bool AnalyzeCode)> AppRiskRequests { get; } = [];
    public Func<AppSnapshot, CancellationToken, Task<AppSnapshot?>>? BackgroundRiskHandler { get; set; }

    public Task<AppSnapshot?> LoadBackgroundAppRiskAsync(AppSnapshot app, CancellationToken cancellationToken)
        => BackgroundRiskHandler?.Invoke(app, cancellationToken) ?? Task.FromResult<AppSnapshot?>(null);

    public Func<AppSnapshot, bool, CancellationToken, Task<AppSnapshot?>>? LoadAppRiskHandler { get; set; }

    public Task<AppSnapshot?> LoadAppRiskAsync(AppSnapshot app, bool analyzeCode, CancellationToken cancellationToken = default)
    {
        AppRiskRequests.Add((app.PackageName, analyzeCode));
        return LoadAppRiskHandler?.Invoke(app, analyzeCode, cancellationToken) ??
            Task.FromResult<AppSnapshot?>(AppInventory.PersonalApps.Concat(AppInventory.WorkApps)
                .FirstOrDefault(item => item.Profile == app.Profile && item.PackageName == app.PackageName) ?? app);
    }

    public Task<DashboardAppInventorySnapshot> LoadAppInventoryAsync(
        DashboardSnapshot profileSnapshot,
        CancellationToken cancellationToken = default)
    {
        AppInventoryLoadCount++;

        return LoadAppInventoryHandler is null
            ? Task.FromResult(AppInventory)
            : LoadAppInventoryHandler(profileSnapshot, cancellationToken);
    }

    public Task<IReadOnlyDictionary<AppItemKey, byte[]?>> LoadAppIconsAsync(
        IReadOnlyList<AppSnapshot> apps,
        CancellationToken cancellationToken = default)
    {
        AppIconLoadRequests.Add(apps.ToArray());

        if (LoadAppIconsHandler is not null)
            return LoadAppIconsHandler(apps, cancellationToken);

        IReadOnlyDictionary<AppItemKey, byte[]?> result = apps.ToDictionary(
            AppItemKey.FromSnapshot,
            app => app.IconPng,
            EqualityComparer<AppItemKey>.Default);

        return Task.FromResult(result);
    }

    public Task<IReadOnlyList<AppLogEntry>> LoadRecentLogsAsync(CancellationToken cancellationToken = default)
    {
        return LoadLogsHandler?.Invoke() ?? Task.FromResult(RecentLogs);
    }

    public string GetDeviceInfoString()
    {
        return "unit-test-device";
    }

    public Task<IReadOnlyList<PermissionSnapshot>> LoadPermissionsAsync(CancellationToken cancellationToken = default)
    {
        PermissionLoadCount++;

        return LoadPermissionsHandler is null
            ? Task.FromResult(Permissions)
            : LoadPermissionsHandler(cancellationToken);
    }

    public Task<OperationResult> RequestPermissionAsync(
        PermissionKind permission,
        CancellationToken cancellationToken = default)
    {
        RequestPermissionCallCount++;
        PermissionRequests.Add(permission);

        return RequestPermissionHandler is null
            ? Task.FromResult(DefaultOperationResult)
            : RequestPermissionHandler(permission, cancellationToken);
    }

    public Task<OperationResult> OpenAppDetailsSettingsAsync(ProfileKind profile, CancellationToken cancellationToken = default)
    {
        AppDetailsSettingsRequests.Add(profile);
        return OpenAppDetailsSettingsHandler is null
            ? Task.FromResult(DefaultOperationResult)
            : OpenAppDetailsSettingsHandler(profile, cancellationToken);
    }

    public Task<bool> LoadOnboardingCompletedAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(OnboardingCompleted);
    }

    public Task<OperationResult> CompleteOnboardingAsync(CancellationToken cancellationToken = default)
    {
        CompleteOnboardingCallCount++;

        return Task.FromResult(DefaultOperationResult);
    }

    public Task<OperationResult> StartProvisioningAsync(CancellationToken cancellationToken = default)
    {
        StartProvisioningCallCount++;

        return Task.FromResult(DefaultOperationResult);
    }

    public Task<OperationResult> StartDirectProvisioningAsync(CancellationToken cancellationToken = default)
    {
        StartDirectProvisioningCallCount++;
        return DirectProvisioningHandler?.Invoke() ?? Task.FromResult(DefaultOperationResult);
    }

    public Task<OperationResult> StartOfflineProvisioningAsync(CancellationToken cancellationToken = default)
    {
        StartOfflineProvisioningCallCount++;

        return Task.FromResult(DefaultOperationResult);
    }

    public Task<OperationResult> OpenWorkProfileSettingsAsync(CancellationToken cancellationToken = default)
    {
        OpenWorkProfileSettingsCallCount++;

        return Task.FromResult(DefaultOperationResult);
    }

    public Func<Task<OperationResult>>? InstallWorkApkHandler { get; set; }

    public Task<OperationResult> InstallWorkApkAsync(CancellationToken cancellationToken = default)
        => InstallWorkApkHandler?.Invoke() ?? Task.FromResult(DefaultOperationResult);

    public Task<OperationResult> CloneAsync(AppSnapshot app, CancellationToken cancellationToken = default)
    {
        AppCommandCalls.Add("Clone");
        CloneRequests.Add(app);

        return CloneHandler is null
            ? Task.FromResult(DefaultOperationResult)
            : CloneHandler(app, cancellationToken);
    }

    public Task<OperationResult> CloneForMoveAsync(AppSnapshot app, CancellationToken cancellationToken = default)
    {
        CloneForMoveCount++;
        return CloneAsync(app, cancellationToken);
    }

    public Task<OperationResult> VerifyWorkCopyAsync(
        AppSnapshot app,
        CancellationToken cancellationToken = default)
    {
        AppCommandCalls.Add("VerifyWorkCopy");
        VerifyWorkCopyRequests.Add(app);

        return VerifyWorkCopyHandler is null
            ? Task.FromResult(DefaultOperationResult)
            : VerifyWorkCopyHandler(app, cancellationToken);
    }

    public Task<OperationResult> UninstallAsync(AppSnapshot app, CancellationToken cancellationToken = default)
    {
        AppCommandCalls.Add("Uninstall");
        UninstallRequests.Add(app);

        return UninstallHandler is null
            ? Task.FromResult(DefaultOperationResult)
            : UninstallHandler(app, cancellationToken);
    }

    public Task<OperationResult> SetFrozenAsync(
        AppSnapshot app,
        bool hidden,
        CancellationToken cancellationToken = default)
    {
        return SetFrozenHandler is null
            ? Task.FromResult(DefaultOperationResult)
            : SetFrozenHandler(app, hidden, cancellationToken);
    }

    public Task<OperationResult> ForceFreezeAsync(AppSnapshot app, CancellationToken cancellationToken = default)
    {
        return ForceFreezeHandler is null
            ? Task.FromResult(DefaultOperationResult)
            : ForceFreezeHandler(app, cancellationToken);
    }

    public Task<OperationResult> CreateShortcutAsync(AppSnapshot app, CancellationToken cancellationToken = default)
    {
        CreateShortcutRequests.Add(app);

        return CreateShortcutHandler is null
            ? Task.FromResult(DefaultOperationResult)
            : CreateShortcutHandler(app, cancellationToken);
    }

    public Task<OperationResult> LaunchAsync(AppSnapshot app, CancellationToken cancellationToken = default)
    {
        LaunchRequests.Add(app);

        return LaunchHandler is null
            ? Task.FromResult(DefaultOperationResult)
            : LaunchHandler(app, cancellationToken);
    }

    public Task<OperationResult> SetInteractionAccessAsync(
        AppSnapshot app,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(DefaultOperationResult);
    }

    public Task<OperationResult> SetLockdownInternetAccessAsync(
        AppSnapshot app,
        bool blocked,
        CancellationToken cancellationToken = default)
    {
        SetLockdownInternetAccessRequests.Add((app, blocked));

        return SetLockdownInternetAccessHandler is null
            ? Task.FromResult(DefaultOperationResult)
            : SetLockdownInternetAccessHandler(app, blocked, cancellationToken);
    }

    public Task<OperationResult> RevokeRuntimePermissionsAsync(
        AppSnapshot app,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(DefaultOperationResult);
    }

    public Task<OperationResult> SaveSettingsAsync(
        AppSettingsSnapshot settings,
        CancellationToken cancellationToken = default)
    {
        SavedSettings.Add(settings);

        return SaveSettingsHandler is null
            ? Task.FromResult(DefaultOperationResult)
            : SaveSettingsHandler(settings, cancellationToken);
    }

    public async Task<(bool SavedLocally, OperationResult Result)> SaveDashboardSettingsAsync(
        AppSettingsSnapshot settings, CancellationToken cancellationToken = default)
    {
        var local = await SaveSettingsAsync(settings, cancellationToken);
        return (local.Succeeded, local.Succeeded ? SettingsSyncResult ?? local : local);
    }

    public List<CommandTransportPreference> SelectedTransportPreferences { get; } = [];

    public void SetCommandTransportPreference(CommandTransportPreference preference)
    {
        SelectedTransportPreferences.Add(preference);
    }

    public Task<OperationResult> OpenDocumentsUiAsync(CancellationToken cancellationToken = default)
    {
        OpenDocumentsUiRequests++;

        return Task.FromResult(DefaultOperationResult);
    }

    public Task<OperationResult> PinFileShuttleShortcutAsync(CancellationToken cancellationToken = default)
    {
        PinFileShuttleShortcutRequests++;
        return Task.FromResult(DefaultOperationResult);
    }

    public Task<IReadOnlyList<AgnosiaModuleSnapshot>> LoadModulesAsync(CancellationToken cancellationToken = default)
    {
        ModuleLoadCount++;

        return LoadModulesHandler?.Invoke(cancellationToken) ?? Task.FromResult(Modules);
    }

    public Task<IReadOnlyList<AgnosiaModuleSnapshot>> LoadModulesAsync(
        IReadOnlyList<PermissionSnapshot> permissions,
        CancellationToken cancellationToken = default)
    {
        ModuleLoadCount++;

        return LoadModulesHandler?.Invoke(cancellationToken) ?? Task.FromResult(Modules);
    }

    public Func<bool, Task<OperationResult>>? SetVpnAutoRestoreHandler { get; set; }

    public Task<OperationResult> SetVpnAutoRestoreEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (SetVpnAutoRestoreHandler is not null) return SetVpnAutoRestoreHandler(enabled);
        DashboardProfile = DashboardProfile with
        {
            Settings = DashboardProfile.Settings with { EnableVpnAfterWorkFreeze = enabled }
        };
        return Task.FromResult(DefaultOperationResult);
    }

    public Task<OperationResult> SetModuleEnabledAsync(
        AgnosiaModuleKind module,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        SetModuleEnabledRequests.Add((module, enabled));

        return SetModuleEnabledHandler is null
            ? Task.FromResult(DefaultOperationResult)
            : SetModuleEnabledHandler(module, enabled, cancellationToken);
    }
}

internal static class TestWorkspaceFactory
{
    public static DashboardWorkspaceViewModel Create(
        TestPlatformServices? services = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        services ??= new TestPlatformServices();

        // Avalonia runs UI callbacks one at a time, including those posted by different workers.
        var uiLock = new Lock();
        ValueTask InvokeImmediatelyAsync(Action action, DispatcherPriority _)
        {
            // A caller posting from another thread may still hold a lock needed by the current callback.
            if (!uiLock.TryEnter())
                return new ValueTask(Task.Run(() => { lock (uiLock) action(); }));

            try
            {
                action();
                return ValueTask.CompletedTask;
            }
            finally
            {
                uiLock.Exit();
            }
        }

        return new DashboardWorkspaceViewModel(
            services,
            services,
            services,
            services,
            services,
            services,
            services,
            new BoundedAppEventLogService(),
            InvokeImmediatelyAsync,
            delayAsync);
    }

    public static AppItemViewModel CreateApp(
        DashboardWorkspaceViewModel owner,
        ProfileKind profile = ProfileKind.Personal,
        string packageName = "com.example.app",
        string label = "Example",
        bool isSystem = false,
        bool isHidden = false,
        bool canLaunch = true,
        bool isInstalled = true,
        bool interactionAllowed = false,
        AppPermissionRiskLevel permissionRiskLevel = AppPermissionRiskLevel.Safe,
        IReadOnlyList<string>? riskyPermissions = null)
    {
        return CreateApp(
            owner,
            TestSnapshots.App(
                profile,
                packageName,
                label,
                isSystem,
                isHidden,
                canLaunch,
                isInstalled,
                interactionAllowed,
                permissionRiskLevel,
                riskyPermissions));
    }

    public static AppItemViewModel CreateApp(DashboardWorkspaceViewModel owner, AppSnapshot snapshot)
    {
        return new AppItemViewModel(owner, snapshot);
    }

    public static PermissionItemViewModel CreatePermission(
        DashboardWorkspaceViewModel owner,
        PermissionKind kind,
        bool isGranted = false,
        bool canRequest = true,
        string grantedLabel = "Granted",
        string requestLabel = "Request")
    {
        return new PermissionItemViewModel(
            owner,
            TestSnapshots.Permission(
                kind,
                isGranted,
                canRequest,
                grantedLabel,
                requestLabel));
    }

    public static PermissionItemViewModel CreatePermission(
        DashboardWorkspaceViewModel owner,
        PermissionSnapshot snapshot)
    {
        return new PermissionItemViewModel(owner, snapshot);
    }
}
