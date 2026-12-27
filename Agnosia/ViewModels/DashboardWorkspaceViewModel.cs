using System.Collections.ObjectModel;
using System.Reflection;
using System.Threading.Channels;
using Agnosia.Models;
using Agnosia.Platform;
using Agnosia.Services;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Agnosia.ViewModels;

public partial class DashboardWorkspaceViewModel : ObservableObject
{
    private long _appControlGeneration;
    private long _moduleDetailsGeneration;
    private const int SearchRefreshDelayMs = 150;
    private const int SettingsSaveDelayMs = 350;
    private const int OnboardingMonitorDelayMs = 1500;
    private const int IconBatchDelayMs = 60;
    private const int MaxIconBatchSize = 24;
    private static readonly TimeSpan ResumeRefreshMinimumInterval = TimeSpan.FromSeconds(2);
    private const string StaleApkMessageMarker = "APK изменился";
    private static readonly PermissionKind[] AppPermissionKinds =
    [
        PermissionKind.WorkProfile,
        PermissionKind.UsageStats,
        PermissionKind.Notifications,
        PermissionKind.PackageInstall
    ];

    private readonly IDashboardPlatformService _dashboardService;
    private readonly IPlatformEventLogReader _platformEventLogReader;
    private readonly IPermissionPlatformService _permissionService;
    private readonly IOnboardingPlatformService _onboardingService;
    private readonly IAppCommandService _appCommandService;
    private readonly ISettingsPlatformService _settingsService;
    private readonly IModulePlatformService _moduleService;
    private readonly IAppEventLogService _eventLogService;
    private readonly Func<Action, DispatcherPriority, ValueTask> _invokeOnUiThreadAsync;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly DebouncedAsyncAction _searchRefreshDebouncer;
    private readonly DashboardSettingsSaveCoordinator _settingsSaveCoordinator;
    private readonly CoalescingRefreshWorker _dashboardRefreshWorker = new();
    private bool _preservePermissionErrorOnResume;
    private bool _permissionResumePending;
    private readonly SemaphoreSlim _iconLoadGate = new(1, 1);
    private readonly Lock _iconBatchProcessorSync = new();
    private readonly Lock _permissionReloadSync = new();
    private readonly Channel<PendingIconLoad> _pendingIconLoads = Channel.CreateUnbounded<PendingIconLoad>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
    private readonly Dictionary<AppItemKey, AppItemViewModel> _appItemCache = [];
    private readonly Dictionary<AgnosiaModuleKind, AgnosiaModuleViewModel> _moduleItemCache = [];
    private volatile IReadOnlyList<PermissionItemViewModel> _permissionItems = [];
    private volatile IReadOnlyList<PermissionItemViewModel> _onboardingPermissionItems = [];
    private readonly ObservableCollection<PermissionItemViewModel> _settingsPermissionItems = [];
    private readonly ObservableCollection<AgnosiaModuleViewModel> _moduleItems = [];
    private AppItemViewModel[] _visibleApps = [];
    private AppItemViewModel[] _personalApps = [];
    private AppItemViewModel[] _workApps = [];
    private DashboardSnapshot? _lastProfileSnapshot;
    private Task? _iconBatchProcessor;
    private Task<bool>? _permissionReloadTask;
    private Task<IReadOnlyList<PermissionSnapshot>>? _permissionLoadTask;
    private int _workProfileGeneration;
    private int _permissionLoadGeneration;
    private bool _initialized;
    private bool _isApplyingSnapshot;
    private bool _isOperationInProgress;
    private bool _workAppRefreshPending;
    private bool _isPreparingOnboardingPermissions;
    private PermissionKind? _pendingResumePermissionKind;
    private int _busyScopeCount;
    private int _activeAppPermissionOperations;
    private int _inventoryLoadGeneration;
    private CancellationTokenSource? _inventoryLoadCancellation;
    private CancellationTokenSource? _onboardingMonitorCancellation;
    private DateTimeOffset? _lastResumeRefreshAt;

    public IReadOnlyList<AppItemViewModel> VisibleApps => _visibleApps;

    public ReadOnlyObservableCollection<PermissionItemViewModel> PermissionItems { get; }

    public IReadOnlyList<PermissionItemViewModel> OnboardingPermissionItems => _onboardingPermissionItems;

    public ReadOnlyObservableCollection<AgnosiaModuleViewModel> Modules { get; }

    public IReadOnlyList<VpnAutomationClientOptionViewModel> VpnAfterFreezeClientOptions { get; }

    public string AppVersion => GetAppVersion();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnsupportedVisible))]
    [NotifyPropertyChangedFor(nameof(IsDashboardVisible))]
    [NotifyPropertyChangedFor(nameof(IsEmptyStateVisible))]
    [NotifyPropertyChangedFor(nameof(IsAppInventoryProgressVisible))]
    [NotifyPropertyChangedFor(nameof(CanOpenAppsSection))]
    [NotifyPropertyChangedFor(nameof(CanOpenModulesSection))]
    [NotifyPropertyChangedFor(nameof(CanOpenSettingsSection))]
    [NotifyPropertyChangedFor(nameof(OverviewHeadline))]
    [NotifyPropertyChangedFor(nameof(OverallStatusText))]
    [NotifyPropertyChangedFor(nameof(OverallStatusCaption))]
    private partial bool HasLoadedSnapshot { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverviewSectionSelected))]
    [NotifyPropertyChangedFor(nameof(IsAppsSectionSelected))]
    [NotifyPropertyChangedFor(nameof(IsModulesSectionSelected))]
    [NotifyPropertyChangedFor(nameof(IsSettingsSectionSelected))]
    private partial DashboardSection SelectedSection { get; set; } = DashboardSection.Overview;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartProvisioning))]
    [NotifyPropertyChangedFor(nameof(OverviewHeadline))]
    [NotifyPropertyChangedFor(nameof(OverallStatusText))]
    [NotifyPropertyChangedFor(nameof(OverallStatusCaption))]
    [NotifyPropertyChangedFor(nameof(IsOperationActive))]
    [NotifyPropertyChangedFor(nameof(IsActivityIndicatorActive))]
    [NotifyCanExecuteChangedFor(nameof(StartProvisioningCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartOfflineProvisioningCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartDirectProvisioningCommand))]
    private partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnsupportedVisible))]
    [NotifyPropertyChangedFor(nameof(IsDashboardVisible))]
    [NotifyPropertyChangedFor(nameof(IsEmptyStateVisible))]
    [NotifyPropertyChangedFor(nameof(IsAppInventoryProgressVisible))]
    [NotifyPropertyChangedFor(nameof(CanStartProvisioning))]
    [NotifyPropertyChangedFor(nameof(CanOpenAppsSection))]
    [NotifyPropertyChangedFor(nameof(CanOpenModulesSection))]
    [NotifyPropertyChangedFor(nameof(CanOpenSettingsSection))]
    [NotifyPropertyChangedFor(nameof(OverviewHeadline))]
    [NotifyPropertyChangedFor(nameof(OverallStatusText))]
    [NotifyPropertyChangedFor(nameof(OverallStatusCaption))]
    [NotifyCanExecuteChangedFor(nameof(StartProvisioningCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartOfflineProvisioningCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartDirectProvisioningCommand))]
    private partial bool IsSupported { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDashboardVisible))]
    [NotifyPropertyChangedFor(nameof(IsEmptyStateVisible))]
    [NotifyPropertyChangedFor(nameof(IsAppInventoryProgressVisible))]
    [NotifyPropertyChangedFor(nameof(CanOpenAppsSection))]
    [NotifyPropertyChangedFor(nameof(CanOpenModulesSection))]
    [NotifyPropertyChangedFor(nameof(CanOpenSettingsSection))]
    [NotifyPropertyChangedFor(nameof(WorkProfileStatusText))]
    [NotifyPropertyChangedFor(nameof(OverviewHeadline))]
    [NotifyPropertyChangedFor(nameof(OverallStatusText))]
    [NotifyPropertyChangedFor(nameof(OverallStatusCaption))]
    public partial bool HasSetup { get; set; }

    [ObservableProperty]
    private partial bool IsSettingUp { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WorkProfileStatusText))]
    [NotifyPropertyChangedFor(nameof(OverviewHeadline))]
    [NotifyPropertyChangedFor(nameof(HasCurrentOverviewInventory))]
    [NotifyPropertyChangedFor(nameof(CanStartProvisioning))]
    [NotifyPropertyChangedFor(nameof(CanContinueOnboardingFromWorkProfile))]
    [NotifyPropertyChangedFor(nameof(IsOnboardingWorkProfileStep))]
    [NotifyPropertyChangedFor(nameof(IsOnboardingPermissionsStep))]
    [NotifyPropertyChangedFor(nameof(OnboardingStepLabel))]
    [NotifyPropertyChangedFor(nameof(OverallStatusText))]
    [NotifyPropertyChangedFor(nameof(OverallStatusCaption))]
    [NotifyCanExecuteChangedFor(nameof(StartProvisioningCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartOfflineProvisioningCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartDirectProvisioningCommand))]
    public partial bool WorkProfileAvailable { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPersonalProfileSelected))]
    [NotifyPropertyChangedFor(nameof(IsWorkProfileSelected))]
    private partial ProfileKind SelectedProfile { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyStateVisible))]
    private partial bool HasLoadedInventory { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyStateVisible))]
    [NotifyPropertyChangedFor(nameof(IsAppInventoryProgressVisible))]
    private partial bool IsInventoryLoading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActivityIndicatorActive))]
    [NotifyPropertyChangedFor(nameof(OverviewHeadline))]
    [NotifyPropertyChangedFor(nameof(OverallStatusText))]
    [NotifyPropertyChangedFor(nameof(OverallStatusCaption))]
    [NotifyPropertyChangedFor(nameof(HasCurrentOverviewInventory))]
    private partial bool IsInventoryLoadInProgress { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrentOverviewInventory))]
    [NotifyPropertyChangedFor(nameof(OverallStatusText))]
    [NotifyPropertyChangedFor(nameof(OverallStatusCaption))]
    private partial bool? LastInventoryLoadSucceeded { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOperationActive))]
    [NotifyPropertyChangedFor(nameof(IsActivityIndicatorActive))]
    [NotifyPropertyChangedFor(nameof(OverviewHeadline))]
    [NotifyPropertyChangedFor(nameof(OverallStatusText))]
    [NotifyPropertyChangedFor(nameof(OverallStatusCaption))]
    [NotifyPropertyChangedFor(nameof(HasCurrentOverviewInventory))]
    public partial bool IsDashboardRefreshing { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = "Ready";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverallStatusText))]
    [NotifyPropertyChangedFor(nameof(OverallStatusCaption))]
    public partial bool StatusIsError { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsShowAllAppsDisabled))]
    public partial bool ShowAllApps { get; set; }

    [ObservableProperty]
    public partial bool DisableVpnBeforeWorkLaunch { get; set; }

    [ObservableProperty]
    public partial bool CrossProfileFileShuttleEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSharingToPersonalProfileDisabled))]
    public partial bool AllowSharingToPersonalProfile { get; set; }

    public bool IsSharingToPersonalProfileDisabled => !AllowSharingToPersonalProfile;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsToggleOnlyVpnAfterFreezeWarningVisible))]
    [NotifyPropertyChangedFor(nameof(IsTunguskaAutomationTokenVisible))]
    [NotifyPropertyChangedFor(nameof(IsWgTunnelSettingsVisible))]
    public partial bool EnableVpnAfterWorkFreeze { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsToggleOnlyVpnAfterFreezeWarningVisible))]
    [NotifyPropertyChangedFor(nameof(IsTunguskaAutomationTokenVisible))]
    [NotifyPropertyChangedFor(nameof(IsWgTunnelSettingsVisible))]
    private partial VpnAutomationClientKind VpnAfterWorkFreezeClient { get; set; } = VpnAutomationClientKind.FlClash;

    [ObservableProperty]
    public partial string TunguskaAutomationToken { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string WgTunnelKey { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string WgTunnelName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsLogWindowOpen { get; set; }

    [ObservableProperty]
    public partial bool IsPermissionsWindowOpen { get; set; }

    [ObservableProperty]
    public partial bool IsModuleDetailsOpen { get; set; }

    [ObservableProperty]
    public partial AgnosiaModuleViewModel? SelectedModule { get; set; }

    [ObservableProperty]
    public partial bool IsAppControlWindowOpen { get; set; }

    [ObservableProperty]
    public partial AppItemViewModel? SelectedApp { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLoggingDisabled))]
    public partial bool LoggingEnabled { get; set; } = true;

    public bool IsShowAllAppsDisabled => !ShowAllApps;

    public bool IsLoggingDisabled => !LoggingEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAutoTransportSelected))]
    [NotifyPropertyChangedFor(nameof(IsProviderTransportSelected))]
    [NotifyPropertyChangedFor(nameof(IsActivityTransportSelected))]
    private partial CommandTransportPreference SelectedCommandTransport { get; set; } = CommandTransportPreference.Auto;

    public bool IsAutoTransportSelected => SelectedCommandTransport == CommandTransportPreference.Auto;
    public bool IsProviderTransportSelected => SelectedCommandTransport == CommandTransportPreference.Provider;
    public bool IsActivityTransportSelected => SelectedCommandTransport == CommandTransportPreference.Activity;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAgnosiaThemeSelected))]
    [NotifyPropertyChangedFor(nameof(IsDarkThemeSelected))]
    [NotifyPropertyChangedFor(nameof(IsLightThemeSelected))]
    private partial AppThemeKind SelectedTheme { get; set; } = AppThemeKind.Agnosia;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LastRefreshTimeText))]
    private partial DateTimeOffset? LastRefreshedAt { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOnboardingVisible))]
    private partial bool OnboardingCompleted { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WorkProfileStatusText))]
    private partial WorkProfileStateKind WorkProfileState { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorkProfileRecoveryVisible))]
    [NotifyPropertyChangedFor(nameof(WorkProfileRecoveryTitle))]
    [NotifyPropertyChangedFor(nameof(WorkProfileRecoveryMessage))]
    [NotifyPropertyChangedFor(nameof(IsWorkProfileRecoveryOnboardingRestart))]
    private partial WorkProfileRecoveryKind WorkProfileRecovery { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorkProfileRecoveryVisible))]
    public partial bool WorkProfileRecoveryDismissed { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOnboardingWelcomeStep))]
    [NotifyPropertyChangedFor(nameof(IsOnboardingWorkProfileStep))]
    [NotifyPropertyChangedFor(nameof(IsOnboardingPermissionsStep))]
    [NotifyPropertyChangedFor(nameof(IsOnboardingFinalStep))]
    [NotifyPropertyChangedFor(nameof(OnboardingStepLabel))]
    [NotifyPropertyChangedFor(nameof(CanContinueOnboardingFromWorkProfile))]
    public partial OnboardingStep OnboardingStep { get; set; } = OnboardingStep.Welcome;

    public int PersonalAppsCount => _personalApps.Length;

    public int WorkAppsCount => _workApps.Length;

    public bool IsPersonalProfileSelected => SelectedProfile == ProfileKind.Personal;

    public bool IsWorkProfileSelected => SelectedProfile == ProfileKind.Work;

    public string WorkProfileStatusText =>
        DashboardStatusTextFormatter.GetWorkProfileStatus(
            WorkProfileState,
            WorkProfileAvailable,
            HasSetup);

    private bool IsOverviewSyncing => IsOperationActive || (IsInventoryLoadInProgress && WorkProfileAvailable);

    private bool HasOverviewError => StatusIsError || LastInventoryLoadSucceeded == false;

    public string OverviewHeadline =>
        DashboardStatusTextFormatter.GetOverviewHeadline(
            HasLoadedSnapshot,
            IsSupported,
            HasSetup,
            IsOverviewSyncing,
            WorkProfileAvailable);

    public string OverallStatusText =>
        DashboardStatusTextFormatter.GetOverallStatusText(
            HasOverviewError,
            HasLoadedSnapshot,
            IsOverviewSyncing,
            IsSupported,
            HasSetup,
            WorkProfileAvailable);

    public string OverallStatusCaption =>
        DashboardStatusTextFormatter.GetOverallStatusCaption(
            HasOverviewError,
            HasLoadedSnapshot,
            IsOverviewSyncing,
            IsSupported,
            HasSetup,
            WorkProfileAvailable);

    public string LogSummary => _eventLogService.Summary;

    public string PermissionSummary => OnboardingPermissionSummary;

    public string OnboardingPermissionSummary
    {
        get
        {
            var items = OnboardingPermissionItems;
            if (items.Count == 0) return "NotChecked";
            var checkedCount = items.Count(item => !item.IsUnavailable);
            return checkedCount < items.Count
                ? $"CheckedCount|{checkedCount}|{items.Count}"
                : $"GrantedCount|{items.Count(item => item.IsGranted)}|{items.Count}";
        }
    }

    public bool AreOnboardingPermissionsGranted
    {
        get
        {
            var items = _permissionItems;
            return AppPermissionKinds.All(kind => items.Any(item => item.Kind == kind && item.IsGranted));
        }
    }

    public bool IsWorkProfileRecoveryVisible =>
        WorkProfileRecovery != WorkProfileRecoveryKind.None
        && !WorkProfileRecoveryDismissed;

    public string WorkProfileRecoveryTitle => WorkProfileRecovery switch
    {
        WorkProfileRecoveryKind.UpdateFailedDeleteWorkProfile => "Обновление не удалось",
        WorkProfileRecoveryKind.ProbablyDeletedRestartOnboarding => "Рабочий профиль удалён",
        WorkProfileRecoveryKind.DeleteWorkProfile => "Удалите рабочий профиль",
        _ => "Проблема с рабочим профилем"
    };

    public string WorkProfileRecoveryMessage => WorkProfileRecovery switch
    {
        WorkProfileRecoveryKind.UpdateFailedDeleteWorkProfile =>
            "Обновление не удалось, удалите профиль.",
        WorkProfileRecoveryKind.ProbablyDeletedRestartOnboarding =>
            "Вероятно, рабочий профиль был удалён или Android завершает его удаление. Нажмите OK, чтобы начать настройку заново.",
        WorkProfileRecoveryKind.DeleteWorkProfile =>
            "Этот профиль недоступен или не управляется Agnosia. Удалите его в настройках Android, затем вернитесь в Agnosia и создайте рабочий профиль заново.",
        _ => string.Empty
    };

    public bool IsWorkProfileRecoveryOnboardingRestart =>
        WorkProfileRecovery == WorkProfileRecoveryKind.ProbablyDeletedRestartOnboarding;

    public bool IsOnboardingVisible => !OnboardingCompleted;

    public bool IsOnboardingWelcomeStep => OnboardingStep == OnboardingStep.Welcome;

    public bool IsOnboardingWorkProfileStep =>
        OnboardingStep == OnboardingStep.WorkProfile
        && !WorkProfileAvailable
        && !_isPreparingOnboardingPermissions;

    public bool IsOnboardingPermissionsStep =>
        OnboardingStep == OnboardingStep.Permissions
        || (OnboardingStep == OnboardingStep.WorkProfile
            && WorkProfileAvailable
            && _permissionItems.Count > 0);

    public bool IsOnboardingFinalStep => OnboardingStep == OnboardingStep.Final;

    public bool CanContinueOnboardingFromWorkProfile => WorkProfileAvailable;

    public string OnboardingStepLabel =>
        IsOnboardingWelcomeStep ? "1" :
        IsOnboardingWorkProfileStep ? "2" :
        IsOnboardingPermissionsStep ? "3" :
        IsOnboardingFinalStep ? "4" :
        string.Empty;


    public string LastRefreshTimeText => LastRefreshedAt?.ToString("HH:mm:ss") ?? string.Empty;

    public int TotalManagedAppsCount => PersonalAppsCount + WorkAppsCount;

    public bool HasCurrentOverviewInventory =>
        WorkProfileAvailable && LastInventoryLoadSucceeded == true && !IsInventoryLoadInProgress && !IsDashboardRefreshing;

    public int HiddenWorkAppsCount => _workApps.Count(app => app.IsHidden);

    public int InteractionAccessAppsCount => _workApps.Count(app => app.InteractionAllowed);

    public bool IsRiskSummaryVisible => RiskEngineModule?.IsEnabled == true;

    internal bool IsLockdownModuleEnabled => LockdownModule?.IsEnabled == true;
    internal bool IsRiskEngineModuleEnabled => RiskEngineModule?.IsEnabled != false;

    public int RiskyAppsCount => CriticalRiskAppsCount + CountRiskyApps(AppPermissionRiskLevel.Dangerous);

    public int CriticalRiskAppsCount => CountRiskyApps(AppPermissionRiskLevel.Critical);

    public string RiskSummarySupportText => $"Критический — {CriticalRiskAppsCount}\nПовышенный — {CountRiskyApps(AppPermissionRiskLevel.Dangerous)}";

    public string RiskCodeCoverageText
    {
        get
        {
            var total = 0;
            var complete = 0;
            var partial = 0;
            var unavailable = 0;
            var withLibraries = 0;
            var checkingInProfile = false;
            foreach (var app in _personalApps.Concat(_workApps))
            {
                if (app.Snapshot.IsSystem || !(app.Snapshot.IsInstalled || app.Snapshot.IsHidden)) continue;
                total++;
                checkingInProfile |= app.Snapshot.PrivacyReport?.CheckingInProfile == true;
                var coverage = app.Snapshot.PrivacyReport?.Coverage;
                if (coverage?.NativeFiles > 0) withLibraries++;
                if (coverage?.HasMore == true) continue;
                if (coverage is { DexRead: 0 })
                {
                    unavailable++;
                    continue;
                }
                switch (app.Snapshot.PrivacyReport?.CodeState)
                {
                    case ApkCheckState.Checked: complete++; break;
                    case ApkCheckState.Unavailable: unavailable++; break;
                    case ApkCheckState.LimitReached or ApkCheckState.Protected or ApkCheckState.Partial: partial++; break;
                }
            }
            if (total == 0) return string.Empty;
            var text = $"Основной код проверен у {complete} из {total}";
            if (partial > 0) text += $"\nЧастично — {partial}";
            if (unavailable > 0) text += $"\nНедоступен — {unavailable}";
            if (withLibraries > 0) text += $"\nС библиотеками — {withLibraries}";
            if (checkingInProfile) text += "\nОбновите список позже, чтобы увидеть результаты рабочего профиля.";
            return text;
        }
    }

    public bool IsPermissionWarningVisible => MissingPermissionCount > 0;

    private int MissingPermissionCount => OnboardingPermissionItems.Count(item => !item.IsGranted && !item.IsUnavailable);

    public string PermissionStateValue
    {
        get
        {
            var items = OnboardingPermissionItems;
            return $"{items.Count(item => item.IsGranted)}/{items.Count(item => !item.IsUnavailable)}";
        }
    }

    public string PermissionStateSupportText => $"Не выдано {MissingPermissionCount}";

    public string LogOutput => _eventLogService.Output;

    public string LogOutputWithDeviceInfo
    {
        get
        {
            var deviceInfo = _platformEventLogReader.GetDeviceInfoString();
            var logs = _eventLogService.Output;
            return _eventLogService.Output.Length == 0
                ? deviceInfo
                : deviceInfo + Environment.NewLine + new string('=', 44) + Environment.NewLine + logs;
        }
    }

    public IReadOnlyList<string> LogLines => _eventLogService.Lines;

    public bool IsUnsupportedVisible => HasLoadedSnapshot && !IsSupported;

    public bool IsDashboardVisible => HasLoadedSnapshot && IsSupported && HasSetup;

    public bool IsOverviewSectionSelected => SelectedSection == DashboardSection.Overview;

    public bool IsAppsSectionSelected => SelectedSection == DashboardSection.Apps;

    public bool IsModulesSectionSelected => SelectedSection == DashboardSection.Modules;

    public bool IsSettingsSectionSelected => SelectedSection == DashboardSection.Settings;

    public bool CanOpenAppsSection => IsDashboardVisible;

    public bool CanOpenModulesSection => IsDashboardVisible;

    public bool CanOpenSettingsSection => IsDashboardVisible;

    public bool HasModules => _moduleItems.Count > 0;

    public bool IsEmptyStateVisible =>
        IsDashboardVisible && HasLoadedInventory && !IsInventoryLoading && _visibleApps.Length == 0;

    public bool IsAppInventoryProgressVisible => IsDashboardVisible && IsInventoryLoading;

    public bool IsAgnosiaThemeSelected => SelectedTheme == AppThemeKind.Agnosia;

    public bool IsDarkThemeSelected => SelectedTheme == AppThemeKind.Dark;

    public bool IsLightThemeSelected => SelectedTheme == AppThemeKind.Light;

    public bool IsToggleOnlyVpnAfterFreezeWarningVisible =>
        EnableVpnAfterWorkFreeze
        && (VpnAfterWorkFreezeClient == VpnAutomationClientKind.Happ
            || VpnAfterWorkFreezeClient == VpnAutomationClientKind.Exclave
            || VpnAfterWorkFreezeClient == VpnAutomationClientKind.Husi
            || VpnAfterWorkFreezeClient == VpnAutomationClientKind.NekoBoxPlus);

    public bool IsTunguskaAutomationTokenVisible =>
        EnableVpnAfterWorkFreeze && VpnAfterWorkFreezeClient == VpnAutomationClientKind.Tunguska;

    public bool IsWgTunnelSettingsVisible =>
        EnableVpnAfterWorkFreeze && VpnAfterWorkFreezeClient == VpnAutomationClientKind.WgTunnel;

    public bool CanStartProvisioning =>
        !IsBusy
        && !_isOperationInProgress
        && IsSupported
        && !WorkProfileAvailable;

    public bool IsOperationActive => IsBusy || _isOperationInProgress || IsDashboardRefreshing;

    public bool IsActivityIndicatorActive =>
        IsOperationActive || IsInventoryLoadInProgress || Volatile.Read(ref _activeAppPermissionOperations) > 0;

    partial void OnSelectedSectionChanged(DashboardSection value)
    {
        _settingsSaveCoordinator.TryStartPendingCatalogRefresh();
        if (value == DashboardSection.Apps)
        {
            StartInventoryLoadIfNeeded();
            foreach (var app in _visibleApps) app.RefreshIconBindings();
            return;
        }

        CancelVisibleIconLoads();
    }

    partial void OnSelectedProfileChanged(ProfileKind value)
    {
        ApkInstallFeedback = null;
        CancelVisibleIconLoads();
        CancelPendingSearchRefresh();
        RefreshVisibleApps();
    }

    partial void OnSearchTextChanged(string value) => QueueSearchRefresh();

    partial void OnOnboardingCompletedChanged(bool value)
    {
        if (value) StopOnboardingMonitor();
    }

    partial void OnWorkProfileAvailableChanged(bool value)
    {
        if (value && OnboardingStep == OnboardingStep.WorkProfile)
        {
            SetPreparingOnboardingPermissions(true);
        }
    }

    public DashboardWorkspaceViewModel() : this(new UnsupportedPlatformBridge())
    {
    }

    public DashboardWorkspaceViewModel(IPlatformBridge platformBridge)
        : this(
            platformBridge,
            platformBridge,
            platformBridge,
            platformBridge,
            platformBridge,
            platformBridge,
            platformBridge,
            new BoundedAppEventLogService())
    {
    }

    public DashboardWorkspaceViewModel(
        IDashboardPlatformService dashboardService,
        IPlatformEventLogReader platformEventLogReader,
        IPermissionPlatformService permissionService,
        IOnboardingPlatformService onboardingService,
        IAppCommandService appCommandService,
        ISettingsPlatformService settingsService,
        IModulePlatformService moduleService,
        IAppEventLogService eventLogService,
        Func<Action, DispatcherPriority, ValueTask>? invokeOnUiThreadAsync = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _dashboardService = dashboardService ?? throw new ArgumentNullException(nameof(dashboardService));
        _platformEventLogReader =
            platformEventLogReader ?? throw new ArgumentNullException(nameof(platformEventLogReader));
        _permissionService = permissionService ?? throw new ArgumentNullException(nameof(permissionService));
        _onboardingService = onboardingService ?? throw new ArgumentNullException(nameof(onboardingService));
        _appCommandService = appCommandService ?? throw new ArgumentNullException(nameof(appCommandService));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _moduleService = moduleService ?? throw new ArgumentNullException(nameof(moduleService));
        _eventLogService = eventLogService ?? throw new ArgumentNullException(nameof(eventLogService));
        _invokeOnUiThreadAsync = invokeOnUiThreadAsync ?? InvokeOnAvaloniaUiThreadAsync;
        _delayAsync = delayAsync ?? Task.Delay;
        _searchRefreshDebouncer = new DebouncedAsyncAction(
            TimeSpan.FromMilliseconds(SearchRefreshDelayMs),
            exception => ReportErrorOnUiThreadAsync(exception, "FilterUpdate"),
            _delayAsync);
        _settingsSaveCoordinator = new DashboardSettingsSaveCoordinator(
            _settingsService,
            TimeSpan.FromMilliseconds(SettingsSaveDelayMs),
            () => !_isApplyingSnapshot && HasLoadedSnapshot,
            () => !IsBusy && !_isOperationInProgress && !IsDashboardRefreshing && HasLoadedSnapshot,
            () => SelectedSection,
            CaptureSettingsSnapshot,
            () => RequestDashboardRefreshAsync(stateChanged: true),
            SetSettingsSaveStatus,
            ResolveExceptionMessage,
            ReportErrorOnUiThreadAsync,
            _delayAsync);
        PermissionItems = new ReadOnlyObservableCollection<PermissionItemViewModel>(_settingsPermissionItems);
        Modules = new ReadOnlyObservableCollection<AgnosiaModuleViewModel>(_moduleItems);
        VpnAfterFreezeClientOptions = CreateVpnAfterFreezeClientOptions();
        SelectedProfile = ProfileKind.Personal;
    }

    public async Task EnsureInitializedAsync()
    {
        if (_initialized) return;

        _initialized = true;
        OnboardingCompleted = await _onboardingService.LoadOnboardingCompletedAsync();
        await RefreshDashboardAsync(false);
        if (!OnboardingCompleted)
        {
            await AdvanceOnboardingAsync(CancellationToken.None);
            StartOnboardingMonitorIfNeeded();
        }
    }

    public void HandlePrimaryActivityResumed()
    {
        if (IsAppControlWindowOpen && SelectedApp is { IsPermissionDetailsExpanded: true } app)
            _ = app.Permissions.RefreshCommand.ExecuteAsync(null);
        var pendingResumePermissionKind = _pendingResumePermissionKind;
        if (pendingResumePermissionKind is not null)
        {
            if (_isOperationInProgress)
            {
                _permissionResumePending = true;
                return;
            }

            _pendingResumePermissionKind = null;
            _ = RefreshPermissionsAfterResumeAsync(pendingResumePermissionKind.Value);
            return;
        }

        // Only the return from a failed permission request should keep that error in place.
        if (_preservePermissionErrorOnResume)
        {
            _preservePermissionErrorOnResume = false;
            if (StatusIsError && (IsPermissionsWindowOpen || IsOnboardingPermissionsStep || IsModuleDetailsOpen))
                return;
        }

        _ = RefreshDashboardAfterResumeAsync();
    }

    public void HandleWorkProfileAvailabilityChanged()
    {
        _ = InvokeOnUiThreadActionAsync(() =>
        {
            if (!_initialized) return;
            lock (_permissionReloadSync)
            {
                _workProfileGeneration++;
                // New actions must await the new result. Keep the platform query for serialization.
                _permissionReloadTask = null;
            }
            _workAppRefreshPending = true;
            TryStartPendingWorkAppRefresh();
        }).AsTask();
    }

    public void HandleWorkAppFrozen(string packageName)
    {
        _ = InvokeOnUiThreadActionAsync(() =>
        {
            // Re-read authoritative state: a delayed callback can belong to a
            // previous launch, and freezing does not require VPN ownership.
            if (_initialized && _appItemCache.ContainsKey(new AppItemKey(ProfileKind.Work, packageName)))
            {
                _workAppRefreshPending = true;
                TryStartPendingWorkAppRefresh();
            }
        }).AsTask();
    }

    private void TryStartPendingWorkAppRefresh()
    {
        if (!_workAppRefreshPending || IsBusy || _isOperationInProgress || IsDashboardRefreshing) return;

        _workAppRefreshPending = false;
        _ = RefreshDashboardAsync(false, stateChanged: true);
    }

    private async Task RefreshDashboardAfterResumeAsync()
    {
        if (!_initialized || IsBusy || _isOperationInProgress) return;

        var now = DateTimeOffset.UtcNow;
        var retryFailedLoad = LastInventoryLoadSucceeded == false;
        if (!retryFailedLoad && !StatusIsError && _lastResumeRefreshAt is not null
            && now - _lastResumeRefreshAt.Value < ResumeRefreshMinimumInterval)
            return;

        _lastResumeRefreshAt = now;
        await RefreshDashboardAsync(false, stateChanged: retryFailedLoad);
    }

    [RelayCommand]
    private Task RefreshAsync() => RequestDashboardRefreshAsync(stateChanged: false);

    private async Task RequestDashboardRefreshAsync(bool stateChanged)
    {
        await _dashboardService.PrepareDashboardRefreshAsync().ConfigureAwait(false);
        await RefreshDashboardAsync(false, stateChanged).ConfigureAwait(false);
    }

    private async Task RefreshDashboardAsync(bool allowDuringOperation, bool stateChanged = false)
    {
        if (!allowDuringOperation && (IsBusy || _isOperationInProgress))
            return;

        await _dashboardRefreshWorker.RunAsync(
                includePermissions => RefreshDashboardCoreAsync(!includePermissions),
                stateChanged: stateChanged || allowDuringOperation,
                includePermissions: !allowDuringOperation)
            .ConfigureAwait(false);
    }

    private async Task RefreshDashboardCoreAsync(bool allowDuringOperation)
    {
        var settingsVersion = 0;
        var profileGeneration = 0;
        await InvokeOnUiThreadActionAsync(() =>
        {
            settingsVersion = _settingsSaveCoordinator.CompletedVersion;
            profileGeneration = _workProfileGeneration;
            IsDashboardRefreshing = true;
            _preservePermissionErrorOnResume = false;
            CancelInventoryLoad(true);
            LastInventoryLoadSucceeded = null;
            StatusIsError = false;
            StatusMessage = "Updating";
        }, DispatcherPriority.Background).ConfigureAwait(false);

        try
        {
            var profileSnapshot = await LoadDashboardProfileOnWorkerAsync().ConfigureAwait(false);
            var permissionSnapshots = profileSnapshot.IsSupported && profileSnapshot.HasSetup && !allowDuringOperation
                ? await LoadPermissionsOnWorkerAsync().ConfigureAwait(false)
                : null;
            var moduleSnapshots = await LoadModulesOnWorkerAsync(permissionSnapshots).ConfigureAwait(false);

            await InvokeOnUiThreadActionAsync(() =>
            {
                if (profileGeneration != _workProfileGeneration) return;
                var filter = _settingsSaveCoordinator.ResolveCatalogFilter(profileSnapshot.Settings.ShowAllApps, settingsVersion);
                if (filter != profileSnapshot.Settings.ShowAllApps)
                    profileSnapshot = profileSnapshot with { Settings = profileSnapshot.Settings with { ShowAllApps = filter } };
                _lastProfileSnapshot = profileSnapshot;
                ApplyProfileSnapshot(profileSnapshot, settingsVersion);
                ApplyModuleSnapshots(moduleSnapshots);
                if (permissionSnapshots is not null) ApplyPermissionSnapshots(permissionSnapshots);

                HasLoadedSnapshot = true;
                StatusMessage = !string.IsNullOrWhiteSpace(profileSnapshot.StatusMessage)
                    ? profileSnapshot.StatusMessage
                    : IsSupported
                        ? IsDashboardVisible ? "LoadingApps" : "Updated"
                        : "NotSupported";
                StatusIsError = WorkProfileRecovery == WorkProfileRecoveryKind.UpdateFailedDeleteWorkProfile;

                if (IsDashboardVisible)
                {
                    StartInventoryLoad(
                        profileSnapshot,
                        showProgress: SelectedSection == DashboardSection.Apps);
                }
                else
                {
                    ApplyInventorySnapshot(DashboardAppInventorySnapshot.Empty);
                    HasLoadedInventory = true;
                }
            }, DispatcherPriority.Background).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await InvokeOnUiThreadActionAsync(() =>
            {
                if (profileGeneration != _workProfileGeneration) return;
                StatusMessage = ResolveExceptionMessage(ex, "UpdateState");
                HasLoadedSnapshot = true;
                HasLoadedInventory = true;
                LastInventoryLoadSucceeded = false;
                StatusIsError = true;
                IsInventoryLoading = false;
            }, DispatcherPriority.Background).ConfigureAwait(false);
        }
        finally
        {
            await ReloadPlatformLogsAsync().ConfigureAwait(false);
            await InvokeOnUiThreadActionAsync(() =>
            {
                IsDashboardRefreshing = false;
                TryStartPendingWorkAppRefresh();
                _settingsSaveCoordinator.TryStartQueued();
                _settingsSaveCoordinator.TryStartPendingCatalogRefresh();
            }, DispatcherPriority.Background).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void SelectPersonal() => SelectedProfile = ProfileKind.Personal;

    [RelayCommand]
    private void SelectWork()
    {
        if (WorkProfileAvailable) SelectedProfile = ProfileKind.Work;
    }

    [RelayCommand]
    private void OpenOverviewSection() => SelectedSection = DashboardSection.Overview;

    [RelayCommand]
    private void OpenAppsSection()
    {
        if (!CanOpenAppsSection) return;
        if (IsAppsSectionSelected) _settingsSaveCoordinator.TryStartPendingCatalogRefresh();
        else SelectedSection = DashboardSection.Apps;
    }

    [RelayCommand]
    private void OpenModulesSection()
    {
        if (CanOpenModulesSection) SelectedSection = DashboardSection.Modules;
    }

    [RelayCommand]
    private void OpenSettingsSection()
    {
        if (CanOpenSettingsSection) SelectedSection = DashboardSection.Settings;
    }

    [RelayCommand]
    private async Task OpenPermissionsAsync()
    {
        await ReloadPermissionsAsync();
        IsPermissionsWindowOpen = true;
    }

    [RelayCommand]
    private async Task OpenDocumentsUiAsync()
    {
        if (SelectedModule?.CanOpenDocumentsUi != true)
        {
            StatusIsError = true;
            StatusMessage = "Сначала включите File Shuttle.";
            return;
        }

        await RunFileShuttleActionAsync(SelectedModule, "Подключаем File Shuttle…",
            () => _settingsService.OpenDocumentsUiAsync(), "DocumentsUiOpened", "DocumentsUiOpenFailed");
    }

    internal Task PinFileShuttleShortcutAsync(AgnosiaModuleViewModel module)
    {
        if (SelectedModule != module || !module.CanOpenDocumentsUi) return Task.CompletedTask;
        return RunFileShuttleActionAsync(module, "Запрашиваем ярлык File Shuttle…",
            () => _settingsService.PinFileShuttleShortcutAsync(),
            "Запрос отправлен лаунчеру.", "Не удалось запросить ярлык File Shuttle.");
    }

    private async Task RunFileShuttleActionAsync(AgnosiaModuleViewModel module, string progress,
        Func<Task<OperationResult>> action, string success, string failure)
    {
        if (!TryBeginOperation()) return;
        var feedback = BeginModuleFeedback(module);
        try
        {
            StatusMessage = progress;
            var result = await action();
            StatusIsError = !result.Succeeded;
            StatusMessage = string.IsNullOrWhiteSpace(result.Message)
                ? result.Succeeded ? success : failure
                : result.Message;
            if (!result.Succeeded) feedback(StatusMessage);
        }
        catch (Exception ex)
        {
            StatusIsError = true;
            StatusMessage = ResolveExceptionMessage(ex, failure);
            feedback(StatusMessage);
        }
        finally
        {
            EndOperation();
        }
    }

    [RelayCommand]
    private void ClosePermissions() => IsPermissionsWindowOpen = false;

    [RelayCommand]
    private void CloseModuleDetails() => CloseModuleDetailsCore();

    [RelayCommand]
    private void CloseAppControlWindow() => CloseAppControl();

    public bool TryHandleBack()
    {
        // Follow the overlay stacking order in MainView, closing only the top layer.
        if (IsWorkProfileRecoveryVisible) DismissWorkProfileRecovery();
        else if (IsOnboardingVisible) return false;
        else if (IsAppControlWindowOpen) CloseAppControl();
        else if (IsModuleDetailsOpen) CloseModuleDetailsCore();
        else if (IsPermissionsWindowOpen) ClosePermissions();
        else if (IsLogWindowOpen) CloseLogs();
        else return false;

        return true;
    }

    internal void OpenModuleDetails(AgnosiaModuleViewModel module)
    {
        ++_moduleDetailsGeneration;
        module.SetOperationFeedback(null);
        SelectedModule = module;
        IsModuleDetailsOpen = true;
    }

    internal void CloseModuleDetailsCore()
    {
        ++_moduleDetailsGeneration;
        SelectedModule?.SetOperationFeedback(null);
        IsModuleDetailsOpen = false;
        SelectedModule = null;
    }

    private Action<string?> BeginModuleFeedback(AgnosiaModuleViewModel module)
    {
        var generation = _moduleDetailsGeneration;
        module.SetOperationFeedback(null);
        return message =>
        {
            if (generation == _moduleDetailsGeneration && IsModuleDetailsOpen && ReferenceEquals(SelectedModule, module))
                module.SetOperationFeedback(message);
        };
    }

    internal void OpenAppControl(AppItemViewModel app)
    {
        CancelBackgroundRiskChecks();
        SelectedApp?.CancelRiskRefresh();
        ++_appControlGeneration;
        app.SetOperationFeedback(null);
        SelectedApp = app;
        IsAppControlWindowOpen = true;
        _ = app.RefreshRiskAsync();
        if (app.IsPermissionDetailsExpanded) _ = app.Permissions.RefreshCommand.ExecuteAsync(null);
    }

    internal async Task RefreshAppRiskAsync(AppItemViewModel app, CancellationToken cancellationToken)
    {
        var generation = _appControlGeneration;
        var requested = app.Snapshot;
        if (requested.IsSystem || !IsRiskEngineModuleEnabled) return;

        async Task<bool> UpdateAsync(bool analyzeCode)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fresh = await _dashboardService.LoadAppRiskAsync(requested, analyzeCode, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (fresh is null || fresh.IsSystem || fresh.PackageName != requested.PackageName || fresh.Profile != requested.Profile)
                throw new InvalidOperationException("Оценка приложения недоступна.");
            var continueWithCode = false;
            await InvokeOnUiThreadActionAsync(() =>
            {
                if (cancellationToken.IsCancellationRequested || !IsRiskEngineModuleEnabled ||
                    generation != _appControlGeneration || SelectedApp is not null && !ReferenceEquals(SelectedApp, app)
                    || app.Snapshot.IsSystem)
                    return;
                var id = requested.PrivacyReport?.InstallationId;
                if (id != app.Snapshot.PrivacyReport?.InstallationId) return;
                app.ApplySnapshot(app.Snapshot.WithPermissionRiskFrom(fresh));
                NotifyRiskMetricsChanged();
                requested = app.Snapshot;
                continueWithCode = requested.PrivacyReport is { } report &&
                    (analyzeCode ? report.Coverage?.HasMore == true : report.NeedsCodeCheck);
            });
            return continueWithCode;
        }

        if (!await UpdateAsync(false)) return;
        while (true)
        {
            var before = requested.PrivacyReport?.Coverage;
            if (!await UpdateAsync(true) || requested.PrivacyReport?.Coverage == before) break;
            await Task.Delay(35, cancellationToken);
        }
    }

    internal AppPermissionsViewModel CreateAppPermissions(AppItemViewModel app)
    {
        var permissions = new AppPermissionsViewModel(_appCommandService, app.Snapshot, app.RefreshRiskAsync);
        // Track the operation lifetime even if its dialog is closed or another app is selected.
        permissions.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(AppPermissionsViewModel.IsBusy)) return;
            Interlocked.Add(ref _activeAppPermissionOperations, permissions.IsBusy ? 1 : -1);
            OnPropertyChanged(nameof(IsActivityIndicatorActive));
        };
        return permissions;
    }

    internal void CloseAppControl()
    {
        SelectedApp?.CancelRiskRefresh();
        ++_appControlGeneration;
        SelectedApp?.SetOperationFeedback(null);
        IsAppControlWindowOpen = false;
        SelectedApp = null;
        StartBackgroundRiskChecks();
    }

    [RelayCommand]
    private void SelectAgnosiaTheme() => SelectedTheme = AppThemeKind.Agnosia;

    [RelayCommand]
    private void SelectDarkTheme() => SelectedTheme = AppThemeKind.Dark;

    [RelayCommand]
    private void SelectLightTheme() => SelectedTheme = AppThemeKind.Light;

    [RelayCommand]
    private void EnableShowAllApps() => ShowAllApps = true;

    [RelayCommand]
    private void DisableShowAllApps() => ShowAllApps = false;

    [RelayCommand]
    private void EnableSharingToPersonalProfile() => AllowSharingToPersonalProfile = true;

    [RelayCommand]
    private void DisableSharingToPersonalProfile() => AllowSharingToPersonalProfile = false;

    [RelayCommand]
    private void EnableLogging() => LoggingEnabled = true;

    [RelayCommand]
    private void DisableLogging() => LoggingEnabled = false;

    [RelayCommand]
    private void SelectAutoTransport() => SelectedCommandTransport = CommandTransportPreference.Auto;

    [RelayCommand]
    private void SelectProviderTransport() => SelectedCommandTransport = CommandTransportPreference.Provider;

    [RelayCommand]
    private void SelectActivityTransport() => SelectedCommandTransport = CommandTransportPreference.Activity;

    [RelayCommand]
    private async Task StartOnboardingAsync()
    {
        if (!WorkProfileAvailable)
        {
            OnboardingStep = OnboardingStep.WorkProfile;
            return;
        }

        SetPreparingOnboardingPermissions(true);
        try
        {
            if (!await EnsurePermissionsLoadedAsync()) return;
            OnboardingStep = OnboardingStep.Permissions;
        }
        finally
        {
            SetPreparingOnboardingPermissions(false);
        }
    }

    [RelayCommand]
    private async Task CheckOnboardingWorkProfileAsync()
    {
        await RefreshAsync();
        await AdvanceOnboardingAsync(CancellationToken.None);
    }

    [RelayCommand]
    private async Task ContinueOnboardingToPermissionsAsync()
    {
        if (!WorkProfileAvailable)
        {
            StatusIsError = true;
            StatusMessage = "CompleteProvisioning";
            return;
        }

        if (!await EnsurePermissionsLoadedAsync()) return;
        OnboardingStep = OnboardingStep.Permissions;
    }

    [RelayCommand]
    private async Task FinishOnboardingAsync()
    {
        BeginBusy();
        try
        {
            if (!await ReloadPermissionsAsync()) return;
            if (!AreOnboardingPermissionsGranted)
            {
                StatusIsError = true;
                StatusMessage = "PermissionRequestFailed";
                OnboardingStep = OnboardingStep.Permissions;
                return;
            }

            if (OnboardingStep != OnboardingStep.Final)
            {
                StatusIsError = false;
                OnboardingStep = OnboardingStep.Final;
                return;
            }

            await CompleteOnboardingAsync();
            if (OnboardingCompleted && CanOpenAppsSection) SelectedSection = DashboardSection.Apps;
        }
        catch (Exception exception)
        {
            await ReportErrorOnUiThreadAsync(exception, "UpdateState");
        }
        finally
        {
            EndBusy();
            _settingsSaveCoordinator.TryStartQueued();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartProvisioning))]
    private Task StartProvisioningAsync() => RunProvisioningAsync(() => _onboardingService.StartProvisioningAsync());

    [RelayCommand(CanExecute = nameof(CanStartProvisioning))]
    private Task StartDirectProvisioningAsync() => RunProvisioningAsync(() => _onboardingService.StartDirectProvisioningAsync());

    public bool SupportsOfflineProvisioning => _onboardingService.SupportsOfflineProvisioning;

    private bool CanStartOfflineProvisioning() => SupportsOfflineProvisioning && CanStartProvisioning;

    [RelayCommand(CanExecute = nameof(CanStartOfflineProvisioning))]
    private Task StartOfflineProvisioningAsync() => SupportsOfflineProvisioning
        ? RunProvisioningAsync(() => _onboardingService.StartOfflineProvisioningAsync())
        : Task.CompletedTask;

    [RelayCommand]
    private async Task OpenWorkProfileSettingsAsync()
    {
        if (!TryBeginOperation()) return;

        BeginBusy();
        try
        {
            var result = await _onboardingService.OpenWorkProfileSettingsAsync();
            StatusIsError = !result.Succeeded;
            StatusMessage = string.IsNullOrWhiteSpace(result.Message) ? "WorkProfileSettingsOpened" : result.Message;
            if (result.Succeeded) MoveToOnboardingStart();
        }
        catch (Exception ex)
        {
            StatusIsError = true;
            StatusMessage = ResolveExceptionMessage(ex, "WorkProfileSettingsOpened");
        }
        finally
        {
            try
            {
                await ReloadPlatformLogsAsync();
            }
            finally
            {
                EndBusy();
                EndOperation();
                _settingsSaveCoordinator.TryStartQueued();
            }
        }
    }

    [RelayCommand]
    private void DismissWorkProfileRecovery() => WorkProfileRecoveryDismissed = true;

    [RelayCommand]
    private void RestartOnboardingFromWorkProfileRecovery() => MoveToOnboardingStart();

    private async Task CompleteOnboardingAsync()
    {
        var result = await _onboardingService.CompleteOnboardingAsync();
        StatusIsError = !result.Succeeded;
        StatusMessage = string.IsNullOrWhiteSpace(result.Message)
            ? "ProvisioningFinished"
            : result.Message;
        if (result.Succeeded)
        {
            OnboardingCompleted = true;
            await RefreshDashboardAsync(true);
        }
    }

    internal Task CloneAsync(AppItemViewModel app)
    {
        return RunAppOperationAsync(
            app,
            snapshot => _appCommandService.CloneAsync(snapshot),
            app.Profile == ProfileKind.Personal
                ? "CopyPersonalToWorkFinished"
                : "CopyWorkToPersonalFinished",
            refreshOnFailure: true);
    }

    internal async Task MoveToWorkAsync(AppItemViewModel app)
    {
        if (!app.CanMoveToWork || !TryBeginOperation()) return;
        var feedback = CreateAppOperationFeedback(app);
        feedback(null);

        try
        {
            var snapshot = app.Snapshot;
            var cloneResult = await _appCommandService.CloneForMoveAsync(snapshot);
            if (!cloneResult.Succeeded)
            {
                StatusIsError = true;
                StatusMessage = ResolveOperationMessage(cloneResult.Message, "CloneFailed");
                feedback(StatusMessage);
                return;
            }

            var verificationResult = await _appCommandService.VerifyWorkCopyAsync(snapshot);
            if (!verificationResult.Succeeded)
            {
                StatusIsError = true;
                StatusMessage = ResolveOperationMessage(verificationResult.Message, "MoveToWorkFailed");
                feedback(StatusMessage);
                return;
            }

            var uninstallResult = await _appCommandService.UninstallAsync(snapshot);
            StatusIsError = !uninstallResult.Succeeded;
            StatusMessage = uninstallResult.Succeeded
                ? "MovedToWork"
                : string.IsNullOrWhiteSpace(uninstallResult.Message)
                    ? "MoveSourceDeleteFailed"
                    : $"MovedToWorkDeleteFailed|{uninstallResult.Message}";
            if (!uninstallResult.Succeeded) feedback(StatusMessage);
        }
        catch (Exception ex)
        {
            StatusIsError = true;
            StatusMessage = ResolveExceptionMessage(ex, "MoveToWorkFailed");
            feedback(StatusMessage);
        }
        finally
        {
            try
            {
                var operationStatusIsError = StatusIsError;
                var operationStatusMessage = StatusMessage;
                await RefreshDashboardAsync(true);
                StatusIsError = operationStatusIsError;
                StatusMessage = operationStatusMessage;
            }
            catch (Exception ex) when (!StatusIsError)
            {
                StatusIsError = true;
                StatusMessage = ResolveExceptionMessage(ex, "RefreshAfterOpFailed");
                feedback(StatusMessage);
            }
            catch (Exception)
            {
                StatusMessage = $"{StatusMessage}|ManualRefreshHint";
            }

            try
            {
                await ReloadPlatformLogsAsync();
            }
            finally
            {
                EndOperation();
                _settingsSaveCoordinator.TryStartQueued();
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasApkInstallFeedback))]
    public partial string? ApkInstallFeedback { get; private set; }

    public bool HasApkInstallFeedback => !string.IsNullOrWhiteSpace(ApkInstallFeedback);

    [RelayCommand]
    private Task InstallWorkApkAsync()
    {
        if (!IsWorkProfileSelected || !WorkProfileAvailable) return Task.CompletedTask;
        return RunOperationAsync(async () =>
            {
                var result = await _appCommandService.InstallWorkApkAsync();
                if (result.Succeeded && IsWorkProfileSelected) ApkInstallFeedback = result.Message;
                return result;
            }, "Приложение установлено в рабочем профиле.", useBusyIndicator: true,
            refreshOnFailure: true, appFeedback: message => ApkInstallFeedback = message);
    }

    internal Task UninstallAsync(AppItemViewModel app) => RunAppOperationAsync(app, snapshot => _appCommandService.UninstallAsync(snapshot), "Deleted");

    internal Task ToggleFrozenAsync(AppItemViewModel app)
    {
        var hidden = !app.IsAgnosiaManaged;
        return RunAppOperationAsync(
            app,
            snapshot => _appCommandService.SetFrozenAsync(snapshot, hidden),
            app.IsAgnosiaManaged ? "Restored" : "Hidden",
            refreshOnSuccess: false,
            // Shortcut creation and keyboard setup can fail after Android changed visibility.
            refreshOnFailure: true,
            updateLocalSnapshot: snapshot => snapshot with { IsHidden = hidden, IsIsolationEnabled = hidden });
    }

    internal Task ForceFreezeAsync(AppItemViewModel app)
    {
        return RunAppOperationAsync(
            app,
            snapshot => _appCommandService.ForceFreezeAsync(snapshot),
            "ForceHidden",
            refreshOnSuccess: false,
            updateLocalSnapshot: snapshot => snapshot with { IsHidden = true, IsIsolationEnabled = true });
    }

    internal Task CreateShortcutAsync(AppItemViewModel app)
    {
        // Preparing shortcut metadata re-hides a temporarily visible work app before pinning.
        var mayHide = app.Snapshot is { Profile: ProfileKind.Work, IsSystem: false };
        return RunAppOperationAsync(app, snapshot => _appCommandService.CreateShortcutAsync(snapshot),
            "ShortcutRequested", refreshOnSuccess: false, refreshOnFailure: mayHide,
            updateLocalSnapshot: mayHide ? snapshot => snapshot with { IsHidden = true } : null);
    }

    internal Task LaunchAsync(AppItemViewModel app)
    {
        return RunAppOperationAsync(
            app,
            snapshot => _appCommandService.LaunchAsync(snapshot),
            "Launching",
            refreshOnSuccess: false);
    }

    internal Task ToggleInteractionAccessAsync(AppItemViewModel app)
    {
        var enabled = !app.InteractionAllowed;
        return RunAppOperationAsync(
            app,
            snapshot => _appCommandService.SetInteractionAccessAsync(snapshot, enabled),
            app.InteractionAllowed ? "InteractionDisabled" : "InteractionEnabled",
            refreshOnSuccess: false,
            updateLocalSnapshot: snapshot => snapshot with { InteractionAllowed = enabled });
    }

    internal Task ToggleInternetAccessAsync(AppItemViewModel app)
    {
        if (!app.CanToggleInternetAccess) return Task.CompletedTask;

        var blocked = !app.IsInternetBlocked;
        return RunAppOperationAsync(
            app,
            snapshot => _appCommandService.SetLockdownInternetAccessAsync(snapshot, blocked),
            app.IsInternetBlocked ? "InternetUnblocked" : "InternetBlocked",
            refreshOnSuccess: false,
            updateLocalSnapshot: snapshot => snapshot with { IsInternetBlocked = blocked });
    }

    internal Task RevokeRuntimePermissionsAsync(AppItemViewModel app)
    {
        if (!app.CanRevokeRuntimePermissions) return Task.CompletedTask;

        return RunAppOperationAsync(
            app,
            snapshot => _appCommandService.RevokeRuntimePermissionsAsync(snapshot),
            "RuntimePermissionsRevoked");
    }

    internal Task SetModuleEnabledAsync(AgnosiaModuleViewModel module, bool enabled) =>
        UpdateModuleAsync(module, enabled, () => _moduleService.SetModuleEnabledAsync(module.Kind, enabled));

    internal Task SetVpnAutoRestoreAsync(AgnosiaModuleViewModel module, bool enabled) =>
        UpdateModuleAsync(module, enabled, async () =>
        {
            var result = await _moduleService.SetVpnAutoRestoreEnabledAsync(enabled);
            // The preference is local. A paused or unreachable profile may prevent a dashboard refresh.
            if (result.Succeeded) EnableVpnAfterWorkFreeze = enabled;
            return result;
        });

    private async Task UpdateModuleAsync(AgnosiaModuleViewModel module, bool enabled, Func<Task<OperationResult>> update)
    {
        if (!TryBeginOperation()) return;

        var feedback = BeginModuleFeedback(module);
        try
        {
            OperationResult result;
            try
            {
                result = await update();
            }
            finally
            {
                // A module can persist locally before the work profile fails to acknowledge it.
                // Reload its settings before a queued save can capture the previous state.
                await RefreshDashboardAsync(true);
            }

            StatusIsError = !result.Succeeded;
            var fallback = enabled ? "ModuleEnabled" : "ModuleDisabled";
            // The profile may already have resumed during the refresh after this unsuccessful command.
            StatusMessage = string.IsNullOrWhiteSpace(result.Message) ||
                            (result.Message == "WorkProfilePaused" && WorkProfileAvailable)
                ? result.Succeeded ? fallback : "ModuleUpdateFailed"
                : result.Message;
            if (!result.Succeeded) feedback(StatusMessage);
        }
        catch (Exception ex)
        {
            StatusIsError = true;
            StatusMessage = ResolveExceptionMessage(ex, "ModuleUpdateFailed");
            feedback(StatusMessage);
        }
        finally
        {
            try
            {
                await ReloadPlatformLogsAsync();
            }
            finally
            {
                EndOperation();
                _settingsSaveCoordinator.TryStartQueued();
            }
        }
    }

    internal Task RequestModuleRequirementAsync(AgnosiaModuleRequirementViewModel requirement)
    {
        var source = SelectedModule?.Requirements.Contains(requirement) == true ? SelectedModule : null;
        return requirement.PermissionKind is { } permissionKind
            ? RequestPermissionKindAsync(permissionKind, requirement.CanRequest, source)
            : Task.CompletedTask;
    }

    internal Task OpenDocumentsUiFromModuleAsync(AgnosiaModuleViewModel module)
    {
        SelectedModule = module;
        return OpenDocumentsUiAsync();
    }

    internal async Task RequestPermissionAsync(PermissionItemViewModel permission)
    {
        await RequestPermissionKindAsync(permission.Kind, permission.CanRequest);
    }

    private async Task RequestPermissionKindAsync(PermissionKind kind, bool canRequest,
        AgnosiaModuleViewModel? source = null)
    {
        if (!canRequest || !TryBeginOperation()) return;

        var feedback = source is null ? null : BeginModuleFeedback(source);
        try
        {
            var refreshOnResume = ShouldRefreshPermissionOnResume(kind);
            if (refreshOnResume) _pendingResumePermissionKind = kind;

            var result = await _permissionService.RequestPermissionAsync(kind);
            StatusIsError = !result.Succeeded;
            StatusMessage = string.IsNullOrWhiteSpace(result.Message)
                ? result.Succeeded ? "PermissionRequestOpened" : "PermissionRequestFailed"
                : result.Message;
            if (!result.Succeeded) feedback?.Invoke(StatusMessage);

            if (!refreshOnResume || !result.Succeeded)
            {
                if (!result.Succeeded) _pendingResumePermissionKind = null;

                if (!await ReloadPermissionsAsync()) return;
                await ReloadModulesAsync();
                await CompleteOnboardingIfReadyAsync();
                _preservePermissionErrorOnResume = refreshOnResume && !result.Succeeded;
            }

            if (kind == PermissionKind.WorkProfile) StartOnboardingMonitorIfNeeded();
        }
        catch (Exception ex)
        {
            StatusIsError = true;
            StatusMessage = ResolveExceptionMessage(ex, "PermissionRequestFailed");
            feedback?.Invoke(StatusMessage);
            _preservePermissionErrorOnResume = _pendingResumePermissionKind is not null;
            _pendingResumePermissionKind = null;
        }
        finally
        {
            try
            {
                await ReloadPlatformLogsAsync();
            }
            finally
            {
                EndOperation();
                _settingsSaveCoordinator.TryStartQueued();
                if (_permissionResumePending)
                {
                    _permissionResumePending = false;
                    HandlePrimaryActivityResumed();
                }
            }
        }
    }

    internal async Task OpenAppDetailsSettingsAsync(PermissionKind permission, ProfileKind profile,
        RestrictedPermissionHelpViewModel help)
    {
        if (!TryBeginOperation()) return;

        var feedback = SelectedModule is { } module &&
                       module.Requirements.Any(item => ReferenceEquals(item.RestrictedSettingsHelp, help))
            ? BeginModuleFeedback(module)
            : null;
        try
        {
            _pendingResumePermissionKind = permission;
            var result = await _permissionService.OpenAppDetailsSettingsAsync(profile);
            if (!result.Succeeded)
            {
                _pendingResumePermissionKind = null;
                _preservePermissionErrorOnResume = true;
            }
            StatusIsError = !result.Succeeded;
            StatusMessage = string.IsNullOrWhiteSpace(result.Message)
                ? result.Succeeded ? "AppDetailsSettingsOpened" : "AppDetailsSettingsFailed"
                : result.Message;
            if (!result.Succeeded) feedback?.Invoke(StatusMessage);
        }
        catch (Exception ex)
        {
            StatusIsError = true;
            StatusMessage = ResolveExceptionMessage(ex, "AppDetailsSettingsFailed");
            feedback?.Invoke(StatusMessage);
            _pendingResumePermissionKind = null;
            _preservePermissionErrorOnResume = true;
        }
        finally
        {
            try
            {
                await ReloadPlatformLogsAsync();
            }
            finally
            {
                EndOperation();
                _settingsSaveCoordinator.TryStartQueued();
                if (_permissionResumePending)
                {
                    _permissionResumePending = false;
                    HandlePrimaryActivityResumed();
                }
            }
        }
    }

    private void ApplyProfileSnapshot(DashboardSnapshot snapshot, int settingsVersion)
    {
        _isApplyingSnapshot = true;
        try
        {
            var previousRecovery = WorkProfileRecovery;
            IsSupported = snapshot.IsSupported;
            HasSetup = snapshot.HasSetup;
            IsSettingUp = snapshot.IsSettingUp;
            WorkProfileAvailable = snapshot.WorkProfileAvailable;
            WorkProfileState = snapshot.WorkProfileState;
            // A pause and resume may both happen between two dashboard reads.
            if (WorkProfileAvailable)
            {
                if (SelectedApp?.OperationFeedback == "WorkProfilePaused") SelectedApp.SetOperationFeedback("WorkProfileRetry");
                if (SelectedModule?.OperationFeedback == "WorkProfilePaused") SelectedModule.SetOperationFeedback(null);
            }

            WorkProfileRecovery = snapshot.WorkProfileRecovery;
            if (WorkProfileRecovery == WorkProfileRecoveryKind.None
                || WorkProfileRecovery != previousRecovery)
                WorkProfileRecoveryDismissed = false;

            if (IsSupported
                && !HasSetup
                && OnboardingCompleted
                && WorkProfileState == WorkProfileStateKind.NoWorkProfile)
            {
                OnboardingCompleted = false;
                OnboardingStep = OnboardingStep.WorkProfile;
            }

            ApplyLoadedSettings(snapshot, settingsVersion);

            LastRefreshedAt = DateTimeOffset.Now;

            if (!WorkProfileAvailable && SelectedProfile == ProfileKind.Work) SelectedProfile = ProfileKind.Personal;

            NotifyOverviewMetricsChanged();

            EnsureSelectedSectionIsAvailable();
        }
        finally
        {
            _isApplyingSnapshot = false;
        }
    }

    private void ApplyInventorySnapshot(DashboardAppInventorySnapshot snapshot)
    {
        var previousRevision = SelectedApp?.Snapshot.PrivacyReport?.InstallationId;
        var retainedKeys = new HashSet<AppItemKey>();
        _personalApps = UpdateAppItems(snapshot.PersonalApps, retainedKeys);
        _workApps = UpdateAppItems(snapshot.WorkApps, retainedKeys);
        DisposeStaleAppItems(retainedKeys);
        StartBackgroundRiskChecks();
        if (SelectedApp is { ShowRiskSection: true } selected &&
            selected.Snapshot.PrivacyReport is { } current &&
            (current.InstallationId != previousRevision ||
             current.NeedsCodeCheck && !selected.IsRiskRefreshing))
            _ = selected.RefreshRiskAsync();

        OnPropertyChanged(nameof(PersonalAppsCount));
        OnPropertyChanged(nameof(WorkAppsCount));
        NotifyOverviewMetricsChanged();

        RefreshVisibleApps();
    }

    private DashboardAppInventorySnapshot PreserveCurrentWorkAppsOnEmpty(
        DashboardSnapshot profileSnapshot,
        DashboardAppInventorySnapshot inventory)
    {
        if (!profileSnapshot.WorkProfileAvailable
            || inventory.WorkApps.Count > 0
            || _workApps.Length == 0)
            return inventory;

        var preservedWorkApps = new AppSnapshot[_workApps.Length];
        for (var index = 0; index < _workApps.Length; index++)
        {
            preservedWorkApps[index] = _workApps[index].Snapshot;
        }

        return inventory with { WorkApps = preservedWorkApps };
    }

    private void RefreshVisibleApps() => SetVisibleApps(AppCatalogFilter.FilterVisibleApps(_personalApps, _workApps, SelectedProfile, SearchText));

    private void QueueSearchRefresh() => _searchRefreshDebouncer.Schedule(RefreshVisibleAppsAfterDelayAsync);

    private async Task RefreshVisibleAppsAfterDelayAsync(CancellationToken cancellationToken)
    {
        var personalApps = _personalApps;
        var workApps = _workApps;
        var selectedProfile = SelectedProfile;
        var searchText = SearchText;
        var visibleApps = await Task.Run(
            () => AppCatalogFilter.FilterVisibleApps(personalApps, workApps, selectedProfile, searchText),
            cancellationToken);

        await InvokeOnUiThreadActionAsync(() =>
        {
            if (!cancellationToken.IsCancellationRequested
                && ReferenceEquals(personalApps, _personalApps)
                && ReferenceEquals(workApps, _workApps)
                && selectedProfile == SelectedProfile
                && string.Equals(searchText, SearchText, StringComparison.Ordinal))
                SetVisibleApps(visibleApps);
        }, DispatcherPriority.Background);
    }

    private void SetVisibleApps(AppItemViewModel[] visibleApps)
    {
        // Existing cards publish their own property changes. Replacing an identical
        // sequence needlessly resets the item containers and scroll state.
        if (_visibleApps.AsSpan().SequenceEqual(visibleApps)) return;

        CancelStaleVisibleIconLoads(visibleApps);
        _visibleApps = visibleApps;
        OnPropertyChanged(nameof(VisibleApps));
        OnPropertyChanged(nameof(IsEmptyStateVisible));
    }

    private void CancelPendingSearchRefresh() => _searchRefreshDebouncer.Cancel();

    private Task RunAppOperationAsync(
        AppItemViewModel app,
        Func<AppSnapshot, Task<OperationResult>> operation,
        string successFallback,
        bool refreshOnSuccess = true,
        Func<AppSnapshot, AppSnapshot>? updateLocalSnapshot = null,
        bool refreshOnFailure = false)
    {
        var feedback = CreateAppOperationFeedback(app);
        return RunOperationAsync(
            () => operation(app.Snapshot),
            successFallback,
            false,
            refreshOnFailure: refreshOnFailure,
            refreshOnSuccess: refreshOnSuccess,
            applyLocalSuccess: updateLocalSnapshot is null
                ? null
                : () => ApplyLocalAppSnapshot(app, updateLocalSnapshot),
            appFeedback: feedback);
    }

    private Action<string?> CreateAppOperationFeedback(AppItemViewModel app)
    {
        var generation = _appControlGeneration;
        return message =>
        {
            if (generation == _appControlGeneration && IsAppControlWindowOpen && ReferenceEquals(SelectedApp, app))
                app.SetOperationFeedback(message);
        };
    }

    private void EnsureSelectedSectionIsAvailable()
    {
        if (!IsDashboardVisible && SelectedSection != DashboardSection.Overview)
            SelectedSection = DashboardSection.Overview;
    }

    private void MoveToOnboardingStart()
    {
        OnboardingCompleted = false;
        OnboardingStep = OnboardingStep.Welcome;
        WorkProfileRecoveryDismissed = true;
    }

    private async Task RunOperationAsync(
        Func<Task<OperationResult>> operation,
        string successFallback,
        bool useBusyIndicator,
        bool refreshOnFailure = false,
        bool refreshOnSuccess = true,
        Action? applyLocalSuccess = null,
        Action<string?>? appFeedback = null)
    {
        if (!TryBeginOperation()) return;
        appFeedback?.Invoke(null);

        if (useBusyIndicator) BeginBusy();

        try
        {
            OperationResult result;
            try
            {
                result = await operation();
            }
            catch (Exception ex) when (refreshOnFailure)
            {
                // A lost or timed-out response does not mean Android rolled the operation back.
                result = OperationResult.Failure(ResolveExceptionMessage(ex, "GenericOperationFailed"));
            }

            StatusIsError = !result.Succeeded;
            StatusMessage = string.IsNullOrWhiteSpace(result.Message) ? successFallback : result.Message;
            if (!result.Succeeded)
                appFeedback?.Invoke(string.IsNullOrWhiteSpace(result.Message) ? "GenericOperationFailed" : result.Message);

            if (result.Succeeded)
            {
                applyLocalSuccess?.Invoke();
                if (refreshOnSuccess) await RefreshDashboardAsync(true);
            }
            else if (refreshOnFailure)
            {
                var failureMessage = StatusMessage;
                try
                {
                    await RefreshDashboardAsync(true);
                }
                catch (Exception)
                {
                    failureMessage = $"{failureMessage}|ManualRefreshHint";
                }
                finally
                {
                    StatusIsError = true;
                    StatusMessage = failureMessage;
                }
            }
            else if (IsStaleInstallSourceMessage(result.Message))
                await RefreshAfterStaleInstallSourceAsync(StatusMessage);
        }
        catch (Exception ex)
        {
            StatusIsError = true;
            StatusMessage = ResolveExceptionMessage(ex, "GenericOperationFailed");
            appFeedback?.Invoke(StatusMessage);
        }
        finally
        {
            try
            {
                await ReloadPlatformLogsAsync();
            }
            finally
            {
                if (useBusyIndicator) EndBusy();

                EndOperation();
                _settingsSaveCoordinator.TryStartQueued();
            }
        }
    }

    private void ApplyLocalAppSnapshot(
        AppItemViewModel app,
        Func<AppSnapshot, AppSnapshot> updateLocalSnapshot)
    {
        app.ApplySnapshot(updateLocalSnapshot(app.Snapshot));
        NotifyOverviewMetricsChanged();

        // A read already in flight may still contain the state from before this command.
        if (IsInventoryLoadInProgress && _lastProfileSnapshot is { } profile)
            StartInventoryLoad(profile, showProgress: IsInventoryLoading);
    }

    private async Task RefreshAfterStaleInstallSourceAsync(string statusMessage)
    {
        await RefreshDashboardAsync(true);
        StatusIsError = true;
        StatusMessage = statusMessage;
    }

    private static bool IsStaleInstallSourceMessage(string? message) => message?.Contains(StaleApkMessageMarker, StringComparison.Ordinal) == true;

    private static bool IsAppPermission(PermissionKind kind)
    {
        return AppPermissionKinds.Contains(kind);
    }

    private static bool ShouldRefreshPermissionOnResume(PermissionKind kind)
    {
        return kind is PermissionKind.Notifications
            or PermissionKind.UsageStats
            or PermissionKind.PackageInstall
            or PermissionKind.PersonalAllFiles
            or PermissionKind.WorkAllFiles
            or PermissionKind.Overlay;
    }

    private bool ShouldReloadModulesAfterPermissionResume(PermissionKind kind)
    {
        return IsModuleDetailsOpen && !IsAppPermission(kind);
    }

    private ValueTask InvokeOnUiThreadActionAsync(
        Action action,
        DispatcherPriority priority = default)
    {
        return _invokeOnUiThreadAsync(
            action,
            priority == default ? DispatcherPriority.Background : priority);
    }

    private async ValueTask<T> InvokeOnUiThreadFuncAsync<T>(
        Func<T> func,
        DispatcherPriority priority = default)
    {
        T result = default!;
        await InvokeOnUiThreadActionAsync(
            () => result = func(),
            priority == default ? DispatcherPriority.Background : priority).ConfigureAwait(false);
        return result;
    }

    private Task<DashboardSnapshot> LoadDashboardProfileOnWorkerAsync()
    {
        return Task.Run(() => _dashboardService.LoadDashboardProfileAsync());
    }

    private Task<IReadOnlyList<AgnosiaModuleSnapshot>> LoadModulesOnWorkerAsync(
        IReadOnlyList<PermissionSnapshot>? permissions = null)
    {
        return Task.Run(() => permissions is null
            ? _moduleService.LoadModulesAsync()
            : _moduleService.LoadModulesAsync(permissions));
    }

    private Task<IReadOnlyList<PermissionSnapshot>> LoadPermissionsOnWorkerAsync()
    {
        lock (_permissionReloadSync)
        {
            // Android cancels an overlapping QueryPermissions. Share a read for the same profile
            // state, but wait out a stale read before asking the newly available profile.
            if (_permissionLoadTask is { IsCompleted: false } && _permissionLoadGeneration == _workProfileGeneration)
                return _permissionLoadTask;

            Task? previous = _permissionLoadTask;
            _permissionLoadGeneration = _workProfileGeneration;
            _permissionLoadTask = Task.Run(async () =>
            {
                if (previous is { IsCompleted: false })
                    await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                return await _permissionService.LoadPermissionsAsync().ConfigureAwait(false);
            });
            return _permissionLoadTask;
        }
    }

    private Task<IReadOnlyList<AppLogEntry>> LoadRecentLogsOnWorkerAsync()
    {
        return Task.Run(() => _platformEventLogReader.LoadRecentLogsAsync());
    }

    private void BeginBusy()
    {
        _busyScopeCount++;
        if (_busyScopeCount == 1) IsBusy = true;
    }

    private void EndBusy()
    {
        if (_busyScopeCount == 0) return;

        _busyScopeCount--;
        if (_busyScopeCount == 0) IsBusy = false;
        TryStartPendingWorkAppRefresh();
        _settingsSaveCoordinator.TryStartPendingCatalogRefresh();
    }

    private static async ValueTask InvokeOnAvaloniaUiThreadAsync(
        Action action,
        DispatcherPriority priority)
    {
        await Dispatcher.UIThread.InvokeAsync(action, priority);
    }

    private bool TryBeginOperation()
    {
        if (IsBusy || _isOperationInProgress) return false;

        _preservePermissionErrorOnResume = false;
        _isOperationInProgress = true;
        OnPropertyChanged(nameof(CanStartProvisioning));
        NotifyOperationStatusChanged();
        StartProvisioningCommand.NotifyCanExecuteChanged();
        StartOfflineProvisioningCommand.NotifyCanExecuteChanged();
        StartDirectProvisioningCommand.NotifyCanExecuteChanged();
        return true;
    }

    private void EndOperation()
    {
        if (!_isOperationInProgress) return;

        _isOperationInProgress = false;
        OnPropertyChanged(nameof(CanStartProvisioning));
        NotifyOperationStatusChanged();
        StartProvisioningCommand.NotifyCanExecuteChanged();
        StartOfflineProvisioningCommand.NotifyCanExecuteChanged();
        StartDirectProvisioningCommand.NotifyCanExecuteChanged();
        TryStartPendingWorkAppRefresh();
        _settingsSaveCoordinator.TryStartPendingCatalogRefresh();
    }

    private void NotifyOperationStatusChanged()
    {
        OnPropertyChanged(nameof(IsOperationActive));
        OnPropertyChanged(nameof(IsActivityIndicatorActive));
        OnPropertyChanged(nameof(OverviewHeadline));
        OnPropertyChanged(nameof(OverallStatusText));
        OnPropertyChanged(nameof(OverallStatusCaption));
    }

    private Task<bool> ReloadPermissionsAsync()
    {
        lock (_permissionReloadSync)
        {
            if (_permissionReloadTask is { IsCompleted: false }) return _permissionReloadTask;

            _permissionReloadTask = ReloadPermissionsCoreAsync(_workProfileGeneration);
            return _permissionReloadTask;
        }
    }

    private Task<bool> EnsurePermissionsLoadedAsync()
    {
        return _permissionItems.Count == 0
            ? ReloadPermissionsAsync()
            : Task.FromResult(true);
    }

    private async Task ReloadModulesAsync()
    {
        var generation = Volatile.Read(ref _workProfileGeneration);
        var snapshots = await LoadModulesOnWorkerAsync().ConfigureAwait(false);

        await InvokeOnUiThreadActionAsync(() =>
        {
            if (generation == _workProfileGeneration) ApplyModuleSnapshots(snapshots);
        }, DispatcherPriority.Background).ConfigureAwait(false);
    }

    private void ApplyModuleSnapshots(IReadOnlyList<AgnosiaModuleSnapshot> snapshots)
    {
        var selectedKind = SelectedModule?.Kind;
        var wasLockdownModuleEnabled = IsLockdownModuleEnabled;
        var wasRiskEngineModuleEnabled = IsRiskEngineModuleEnabled;
        var retainedKinds = new HashSet<AgnosiaModuleKind>();

        _moduleItems.Clear();
        foreach (var snapshot in snapshots)
        {
            retainedKinds.Add(snapshot.Kind);
            if (!_moduleItemCache.TryGetValue(snapshot.Kind, out var module))
            {
                module = new AgnosiaModuleViewModel(this, snapshot);
                _moduleItemCache[snapshot.Kind] = module;
            }
            else
            {
                module.ApplySnapshot(snapshot);
            }

            _moduleItems.Add(module);
        }

        DisposeStaleModuleItems(retainedKinds);

        if (selectedKind is { } kind && _moduleItemCache.TryGetValue(kind, out var selectedModule))
        {
            SelectedModule = selectedModule;
        }
        else if (IsModuleDetailsOpen)
        {
            CloseModuleDetailsCore();
        }

        OnPropertyChanged(nameof(HasModules));
        if (wasLockdownModuleEnabled != IsLockdownModuleEnabled) NotifyLockdownModuleStateChanged();
        if (wasRiskEngineModuleEnabled != IsRiskEngineModuleEnabled)
        {
            foreach (var app in _appItemCache.Values) app.NotifyRiskEngineModuleStateChanged();
            StartBackgroundRiskChecks();
        }
        NotifyOverviewMetricsChanged();
    }

    private async Task<bool> ReloadPermissionsCoreAsync(int profileGeneration)
    {
        IReadOnlyList<PermissionSnapshot> snapshots;
        try
        {
            snapshots = await LoadPermissionsOnWorkerAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await InvokeOnUiThreadActionAsync(() =>
            {
                if (profileGeneration != _workProfileGeneration) return;
                StatusMessage = ResolveExceptionMessage(exception, "UpdateState");
                StatusIsError = true;
            }, DispatcherPriority.Background);
            return false;
        }

        return await InvokeOnUiThreadFuncAsync(() =>
        {
            if (profileGeneration != _workProfileGeneration) return false;
            ApplyPermissionSnapshots(snapshots);
            return true;
        }, DispatcherPriority.Background).ConfigureAwait(false);
    }

    private void ApplyPermissionSnapshots(IReadOnlyList<PermissionSnapshot> snapshots)
    {
        var items = snapshots.Select(snapshot => new PermissionItemViewModel(this, snapshot)).ToArray();
        var settings = items.Where(item => IsAppPermission(item.Kind) && item.Kind != PermissionKind.WorkProfile)
            .ToArray();

        // Settings keeps its bound collection. Summary readers must never see its intermediate Clear/Add states.
        _settingsPermissionItems.Clear();
        foreach (var item in settings) _settingsPermissionItems.Add(item);
        _permissionItems = items;
        _onboardingPermissionItems = Array.AsReadOnly(settings);

        OnPropertyChanged(nameof(PermissionSummary));
        OnPropertyChanged(nameof(OnboardingPermissionItems));
        OnPropertyChanged(nameof(OnboardingPermissionSummary));
        OnPropertyChanged(nameof(AreOnboardingPermissionsGranted));
        OnPropertyChanged(nameof(IsOnboardingPermissionsStep));
        OnPropertyChanged(nameof(OnboardingStepLabel));
        NotifyOverviewMetricsChanged();
    }

    private async Task RefreshPermissionsAfterResumeAsync(PermissionKind kind)
    {
        if (!_initialized
            || (!IsPermissionsWindowOpen && !IsOnboardingPermissionsStep && !IsModuleDetailsOpen))
            return;

        try
        {
            if (!await ReloadPermissionsAsync()) return;
            if (ShouldReloadModulesAfterPermissionResume(kind))
                await ReloadModulesAsync();

            await CompleteOnboardingIfReadyAsync();
        }
        catch (Exception ex)
        {
            await ReportErrorOnUiThreadAsync(ex, "PermissionRequestFailed");
        }
    }

    private async Task ReportErrorOnUiThreadAsync(Exception exception, string fallbackMessage)
    {
        await InvokeOnUiThreadActionAsync(() =>
        {
            StatusIsError = true;
            StatusMessage = ResolveExceptionMessage(exception, fallbackMessage);
        }, DispatcherPriority.Background);
    }

    private static string ResolveOperationMessage(string? message, string fallback)
    {
        return string.IsNullOrWhiteSpace(message) ? fallback : message;
    }

    private static string ResolveExceptionMessage(Exception _, string fallback)
    {
        return fallback;
    }

    private static string GetAppVersion()
    {
        return typeof(DashboardWorkspaceViewModel)
            .Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion
            .Split('+')[0] ?? "0.9";
    }

    private AppItemViewModel[] UpdateAppItems(
        IReadOnlyList<AppSnapshot> snapshots,
        HashSet<AppItemKey> retainedKeys)
    {
        var result = new AppItemViewModel[snapshots.Count];
        for (var index = 0; index < snapshots.Count; index++)
        {
            var snapshot = snapshots[index];
            var key = new AppItemKey(snapshot.Profile, snapshot.PackageName);
            retainedKeys.Add(key);
            if (_appItemCache.TryGetValue(key, out var app))
            {
                app.ApplySnapshot(snapshot);
            }
            else
            {
                app = new AppItemViewModel(this, snapshot);
                _appItemCache[key] = app;
            }

            result[index] = app;
        }

        return result;
    }

    private void DisposeStaleAppItems(HashSet<AppItemKey> retainedKeys)
    {
        List<AppItemKey>? staleKeys = null;
        foreach (var key in _appItemCache.Keys)
        {
            if (retainedKeys.Contains(key)) continue;

            staleKeys ??= [];
            staleKeys.Add(key);
        }

        if (staleKeys is null) return;

        foreach (var staleKey in staleKeys)
        {
            var staleApp = _appItemCache[staleKey];
            if (ReferenceEquals(SelectedApp, staleApp)) CloseAppControl();

            staleApp.Dispose();
            _appItemCache.Remove(staleKey);
        }
    }

    private void DisposeStaleModuleItems(HashSet<AgnosiaModuleKind> retainedKinds)
    {
        List<AgnosiaModuleKind>? staleKinds = null;
        foreach (var kind in _moduleItemCache.Keys)
        {
            if (retainedKinds.Contains(kind)) continue;

            staleKinds ??= [];
            staleKinds.Add(kind);
        }

        if (staleKinds is null) return;

        foreach (var staleKind in staleKinds)
        {
            if (SelectedModule?.Kind == staleKind) CloseModuleDetailsCore();

            _moduleItemCache.Remove(staleKind);
        }
    }

    private void CancelVisibleIconLoads()
    {
        foreach (var app in _visibleApps) app.CancelIconLoad();
    }

    private void CancelStaleVisibleIconLoads(AppItemViewModel[] nextVisibleApps)
    {
        if (_visibleApps.Length == 0) return;

        var nextVisibleKeys = nextVisibleApps
            .Select(app => AppItemKey.FromSnapshot(app.Snapshot))
            .ToHashSet();
        foreach (var app in _visibleApps)
            if (!nextVisibleKeys.Contains(AppItemKey.FromSnapshot(app.Snapshot)))
                app.CancelIconLoad();
    }

    private void NotifyOverviewMetricsChanged()
    {
        OnPropertyChanged(nameof(TotalManagedAppsCount));
        OnPropertyChanged(nameof(HiddenWorkAppsCount));
        OnPropertyChanged(nameof(InteractionAccessAppsCount));
        OnPropertyChanged(nameof(IsRiskSummaryVisible));
        NotifyRiskMetricsChanged();
        OnPropertyChanged(nameof(IsPermissionWarningVisible));
        OnPropertyChanged(nameof(PermissionStateValue));
        OnPropertyChanged(nameof(PermissionStateSupportText));
    }

    private void NotifyRiskMetricsChanged()
    {
        OnPropertyChanged(nameof(RiskyAppsCount));
        OnPropertyChanged(nameof(CriticalRiskAppsCount));
        OnPropertyChanged(nameof(RiskSummarySupportText));
        OnPropertyChanged(nameof(RiskCodeCoverageText));
    }

    private AgnosiaModuleViewModel? RiskEngineModule =>
        _moduleItems.FirstOrDefault(module => module.Kind == AgnosiaModuleKind.RiskEngine);

    private AgnosiaModuleViewModel? LockdownModule =>
        _moduleItems.FirstOrDefault(module => module.Kind == AgnosiaModuleKind.Lockdown);

    private void NotifyLockdownModuleStateChanged()
    {
        foreach (var app in _appItemCache.Values)
            app.NotifyLockdownModuleStateChanged();
    }

    private int EnabledModulesCount =>
        _moduleItems.Count(module => module.State == AgnosiaModuleState.Enabled);

    private int ModulesRequiringAttentionCount =>
        _moduleItems.Count(module => module.State is AgnosiaModuleState.PartiallyEnabled or AgnosiaModuleState.Unavailable);

    private int CountRiskyApps(AppPermissionRiskLevel level)
    {
        return _personalApps.Concat(_workApps)
            .Count(app =>
                app.ShowPermissionRiskIndicator
                && app.PermissionRiskLevel == level);
    }
}
