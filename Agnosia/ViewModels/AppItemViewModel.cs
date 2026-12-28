using Agnosia.Models;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Agnosia.ViewModels;

public partial class AppItemViewModel : ObservableObject, IDisposable
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOperationFeedback))]
    public partial string? OperationFeedback { get; private set; }

    public bool HasOperationFeedback => !string.IsNullOrWhiteSpace(OperationFeedback);

    internal void SetOperationFeedback(string? message) => OperationFeedback = message;

    private static readonly TimeSpan[] IconRetryDelays =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(20),
        TimeSpan.FromSeconds(30)
    ];
    private static readonly IReadOnlyList<string> EmptyRiskyPermissions = [];
    private static readonly AppPermissionRiskScoreBreakdown EmptyRiskScoreBreakdown =
        AppPermissionRiskScoreBreakdown.Empty;

    private readonly DashboardWorkspaceViewModel _owner;
    private bool _iconLoadRequested;
    private bool _disposed;
    private int _iconLoadAttempts;
    private Bitmap? _icon;
    private CancellationTokenSource? _iconLoadCancellation;
    private CancellationTokenSource? _iconRetryCancellation;
    private string? _riskyPermissionsText;
    private string? _manifestPermissionsText;
    private string? _runtimePermissionsText;
    private string[]? _permissionRiskReasons;
    private AppPermissionsViewModel? _permissions;
    private AppRiskReportViewModel? _riskReport;
    private CancellationTokenSource? _riskRefresh;

    [ObservableProperty]
    public partial bool IsRiskRefreshing { get; set; }

    [ObservableProperty]
    public partial bool RiskRefreshFailed { get; set; }

    [ObservableProperty]
    public partial bool IsPermissionDetailsExpanded { get; set; }

    [ObservableProperty]
    public partial bool IsRiskReportExpanded { get; set; }

    [ObservableProperty]
    public partial bool IsAdditionalRiskInfoExpanded { get; set; }

    public AppItemViewModel(DashboardWorkspaceViewModel owner, AppSnapshot snapshot)
    {
        _owner = owner;
        Snapshot = snapshot;
    }

    public AppSnapshot Snapshot { get; private set; }

    public AppPermissionsViewModel Permissions => _permissions ??= _owner.CreateAppPermissions(this);

    internal async Task RefreshRiskAsync()
    {
        if (_disposed || !ShowRiskSection) return;
        CancelRiskRefresh();
        using var refresh = new CancellationTokenSource();
        _riskRefresh = refresh;
        try
        {
            IsRiskRefreshing = true;
            RiskRefreshFailed = false;
            await _owner.RefreshAppRiskAsync(this, refresh.Token);
        }
        catch (OperationCanceledException) when (refresh.IsCancellationRequested) { }
        catch (Exception)
        {
            if (ReferenceEquals(_riskRefresh, refresh)) RiskRefreshFailed = true;
        }
        finally
        {
            if (ReferenceEquals(_riskRefresh, refresh))
            {
                _riskRefresh = null;
                IsRiskRefreshing = false;
            }
        }
    }

    internal void CancelRiskRefresh()
    {
        var previous = _riskRefresh;
        _riskRefresh = null;
        previous?.Cancel();
        IsRiskRefreshing = false;
    }

    partial void OnIsPermissionDetailsExpandedChanged(bool value)
    {
        if (value) _ = Permissions.RefreshCommand.ExecuteAsync(null);
    }

    public string PackageName => Snapshot.PackageName;

    public string Label => Snapshot.Label;

    public ProfileKind Profile => Snapshot.Profile;

    public bool IsHidden => Snapshot.IsHidden;

    public bool InteractionAllowed => Snapshot.InteractionAllowed;

    public bool IsInternetBlocked => Snapshot.IsInternetBlocked;

    public AppPermissionRiskLevel PermissionRiskLevel => Snapshot.PermissionRiskLevel;

    public AppRiskReportViewModel RiskReport => _riskReport ??= AppRiskReportBuilder.Build(
        _owner.IsLockdownModuleEnabled ? Snapshot : Snapshot with { IsInternetBlocked = false },
        _owner.IsRiskEngineModuleEnabled, IsRiskRefreshing, RiskRefreshFailed);

    public IReadOnlyList<AppRiskReportSectionViewModel> ExpandedRiskSections =>
        IsRiskReportExpanded && ShowRiskSection ? RiskReport.Sections : [];

    public IReadOnlyList<string> ExpandedAdditionalChecks =>
        IsRiskReportExpanded && IsAdditionalRiskInfoExpanded && ShowRiskSection ? RiskReport.AdditionalChecks : [];

    partial void OnIsAdditionalRiskInfoExpandedChanged(bool value) =>
        OnPropertyChanged(nameof(ExpandedAdditionalChecks));

    partial void OnIsRiskReportExpandedChanged(bool value)
    {
        if (!value) IsAdditionalRiskInfoExpanded = false;
        OnPropertyChanged(nameof(ExpandedRiskSections));
        if (IsAdditionalRiskInfoExpanded) OnPropertyChanged(nameof(ExpandedAdditionalChecks));
    }

    partial void OnIsRiskRefreshingChanged(bool value) => InvalidateRiskReport(sectionsChanged: false);

    partial void OnRiskRefreshFailedChanged(bool value) => InvalidateRiskReport(sectionsChanged: false);

    private void InvalidateRiskReport(bool sectionsChanged = true)
    {
        _riskReport = null;
        OnPropertyChanged(nameof(RiskReport));
        if (sectionsChanged && IsRiskReportExpanded) OnPropertyChanged(nameof(ExpandedRiskSections));
        if (sectionsChanged && IsAdditionalRiskInfoExpanded) OnPropertyChanged(nameof(ExpandedAdditionalChecks));
    }

    public bool ShowRiskSection => !Snapshot.IsSystem && (Snapshot.IsInstalled || Snapshot.IsHidden) &&
                                   _owner.IsRiskEngineModuleEnabled;

    public IReadOnlyList<string> RiskyPermissions => Snapshot.RiskyPermissions ?? EmptyRiskyPermissions;

    public bool HasRiskyPermissions => RiskyPermissions.Count > 0;

    public string RiskyPermissionsText =>
        _riskyPermissionsText ??= AppPermissionRiskTextFormatter.FormatPermissionInlineList(RiskyPermissions);

    public IReadOnlyList<string> ManifestPermissions => Snapshot.ManifestPermissions ?? EmptyRiskyPermissions;

    public IReadOnlyList<string> RuntimePermissions => Snapshot.RuntimePermissions ?? EmptyRiskyPermissions;

    public IReadOnlyList<string> MatchedPermissionRiskRuleIds =>
        Snapshot.MatchedPermissionRiskRuleIds ?? EmptyRiskyPermissions;

    public AppPermissionRiskScoreBreakdown PermissionRiskScoreBreakdown =>
        Snapshot.PermissionRiskScoreBreakdown ?? EmptyRiskScoreBreakdown;

    public bool HasManifestPermissions => ManifestPermissions.Count > 0;

    public bool HasRuntimePermissions => RuntimePermissions.Count > 0;

    public bool HasPermissionDetails => HasManifestPermissions || HasRuntimePermissions;

    public bool CanRevokeRuntimePermissions =>
        AppItemPresentation.CanRevokeRuntimePermissions(Snapshot, HasRuntimePermissions);

    public string ManifestPermissionsText =>
        _manifestPermissionsText ??= AppPermissionRiskTextFormatter.FormatPermissionBlockList(ManifestPermissions);

    public string RuntimePermissionsText =>
        _runtimePermissionsText ??= AppPermissionRiskTextFormatter.FormatPermissionBlockList(RuntimePermissions);

    public string PermissionRiskSummaryText => Snapshot.PermissionRiskAvailable
        ? AppPermissionRiskTextFormatter.BuildRiskSummary(PermissionRiskLevel)
        : "Оценка разрешений недоступна";

    public IReadOnlyList<string> PermissionRiskReasons => GetPermissionRiskReasons();

    public bool HasPermissionRiskReasons => GetPermissionRiskReasons().Length > 0;

    public bool ShowPermissionRiskReasons => HasPermissionRiskReasons;

    public bool IsPermissionRiskSafe => Snapshot.PermissionRiskAvailable && PermissionRiskLevel == AppPermissionRiskLevel.Safe;

    public bool IsPermissionRiskDangerous => Snapshot.PermissionRiskAvailable && PermissionRiskLevel == AppPermissionRiskLevel.Dangerous;

    public bool IsPermissionRiskCritical => Snapshot.PermissionRiskAvailable && PermissionRiskLevel == AppPermissionRiskLevel.Critical;

    public bool ShowPermissionRiskIndicator => AppItemPresentation.ShouldShowPermissionRiskIndicator(Snapshot);

    public string PermissionRiskTooltip => PermissionRiskSummaryText;

    public string Monogram => AppItemPresentation.GetMonogram(Snapshot.Label);

    public Bitmap? Icon
    {
        get
        {
            RequestIconLoad();
            return _icon;
        }

        private set
        {
            if (ReferenceEquals(_icon, value)) return;

            var previousIcon = _icon;
            if (SetProperty(ref _icon, value)) previousIcon?.Dispose();
        }
    }

    public bool HasIcon
    {
        get
        {
            RequestIconLoad();
            return _icon is not null;
        }
    }

    public bool ShowMonogram
    {
        get
        {
            RequestIconLoad();
            return _icon is null;
        }
    }

    public string StatusTagLabel => AppItemPresentation.GetStatusTagLabel(Snapshot);

    public string ProfileLabel => AppItemPresentation.GetProfileLabel(Profile);

    public bool HasStatusTag => StatusTagLabel.Length > 0;

    public bool ShowSecondaryRow => AppItemPresentation.ShouldShowSecondaryRow(Snapshot);

    public bool ShowWorkControls => AppItemPresentation.ShouldShowWorkControls(Profile);

    public bool IsAgnosiaManaged => AppItemPresentation.IsAgnosiaManaged(Snapshot);

    public bool CanClone => AppItemPresentation.CanClone(Snapshot);

    public bool CanMoveToWork => AppItemPresentation.CanMoveToWork(Snapshot);

    public bool CanUninstall => AppItemPresentation.CanUninstall(Snapshot);

    public bool CanFreeze => AppItemPresentation.CanFreeze(Snapshot);

    public bool CanToggleInternetAccess => AppItemPresentation.CanToggleInternetAccess(Snapshot);

    public bool ShowInternetAccessControl => CanToggleInternetAccess && _owner.IsLockdownModuleEnabled;

    public bool ShowLaunch => AppItemPresentation.ShouldShowLaunch(Snapshot);

    public string LaunchLabel => AppItemPresentation.GetLaunchLabel(Snapshot);

    public string CloneLabel => AppItemPresentation.GetCloneLabel(Profile);

    public static string MoveToWorkLabel => "MoveToWork";

    public static string AgnosiaIsolationLabel => "AgnosiaIsolation";

    public static string ForceFreezeLabel => "ForceFreeze";

    public static string CreateShortcutLabel => "CreateShortcut";

    public static string UninstallLabel => "Uninstall";

    public string InteractionLabel => AppItemPresentation.GetInteractionLabel(InteractionAllowed);

    public string InternetAccessLabel => AppItemPresentation.GetInternetAccessLabel(IsInternetBlocked);

    [RelayCommand(CanExecute = nameof(CanClone))]
    private Task CloneAsync()
    {
        return _owner.CloneAsync(this);
    }

    [RelayCommand(CanExecute = nameof(CanMoveToWork))]
    private Task MoveToWorkAsync()
    {
        return _owner.MoveToWorkAsync(this);
    }

    [RelayCommand(CanExecute = nameof(CanUninstall))]
    private Task UninstallAsync()
    {
        return _owner.UninstallAsync(this);
    }

    [RelayCommand(CanExecute = nameof(CanFreeze))]
    private Task ToggleFrozenAsync()
    {
        return _owner.ToggleFrozenAsync(this);
    }

    [RelayCommand(CanExecute = nameof(CanFreeze))]
    private Task ForceFreezeAsync()
    {
        return _owner.ForceFreezeAsync(this);
    }

    [RelayCommand(CanExecute = nameof(ShowWorkControls))]
    private Task CreateShortcutAsync()
    {
        return _owner.CreateShortcutAsync(this);
    }

    [RelayCommand(CanExecute = nameof(ShowLaunch))]
    private Task LaunchAsync()
    {
        return _owner.LaunchAsync(this);
    }

    [RelayCommand(CanExecute = nameof(ShowWorkControls))]
    private Task ToggleInteractionAccessAsync()
    {
        return _owner.ToggleInteractionAccessAsync(this);
    }

    [RelayCommand(CanExecute = nameof(CanToggleInternetAccess))]
    private Task ToggleInternetAccessAsync()
    {
        return _owner.ToggleInternetAccessAsync(this);
    }

    [RelayCommand(CanExecute = nameof(CanRevokeRuntimePermissions))]
    private Task RevokeRuntimePermissionsAsync()
    {
        return _owner.RevokeRuntimePermissionsAsync(this);
    }

    [RelayCommand]
    private void OpenControls()
    {
        _owner.OpenAppControl(this);
    }

    [RelayCommand]
    private void CloseControls()
    {
        _owner.CloseAppControl();
    }

    public void Dispose()
    {
        if (_disposed) return;

        _disposed = true;
        CancelRiskRefresh();
        _iconLoadCancellation?.Cancel();
        _iconLoadCancellation = null;
        _iconRetryCancellation?.Cancel();
        _iconRetryCancellation = null;
        _icon?.Dispose();
        _icon = null;
    }

    public void ApplySnapshot(AppSnapshot snapshot)
    {
        if (!string.Equals(Snapshot.PackageName, snapshot.PackageName, StringComparison.Ordinal)
            || Snapshot.Profile != snapshot.Profile)
            throw new InvalidOperationException("App item identity cannot be changed.");

        var previous = Snapshot;
        if (previous.PermissionRiskAvailable && snapshot.PermissionRiskAvailable &&
            previous.PermissionRiskEvaluatedAtUtc is { } currentTime &&
            snapshot.PermissionRiskEvaluatedAtUtc is { } incomingTime && incomingTime < currentTime)
            snapshot = snapshot.WithPermissionRiskFrom(previous);
        Snapshot = snapshot;
        _permissions?.UpdateAppSnapshot(snapshot);

        if (!ReferenceEquals(previous.PrivacyReport, snapshot.PrivacyReport)
            || !ReferenceEquals(previous.PermissionRiskFindings, snapshot.PermissionRiskFindings)
            || previous.PermissionRiskEvaluatedAtUtc != snapshot.PermissionRiskEvaluatedAtUtc
            || previous.PermissionRiskLevel != snapshot.PermissionRiskLevel
            || previous.PermissionRiskAvailable != snapshot.PermissionRiskAvailable
            || !StringListsEqual(previous.PermissionRiskUnavailableChecks, snapshot.PermissionRiskUnavailableChecks)
            || previous.IsSystem != snapshot.IsSystem || previous.IsInstalled != snapshot.IsInstalled
            || previous.IsHidden != snapshot.IsHidden)
        {
            InvalidateRiskReport();
            OnPropertyChanged(nameof(ShowRiskSection));
        }

        if (!ByteArraysEqual(previous.IconPng, snapshot.IconPng)) ResetIcon();

        if (!string.Equals(previous.Label, snapshot.Label, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(Label));
            OnPropertyChanged(nameof(Monogram));
        }

        if (previous.IsHidden != snapshot.IsHidden)
        {
            OnPropertyChanged(nameof(IsHidden));
            OnPropertyChanged(nameof(IsAgnosiaManaged));
            OnPropertyChanged(nameof(StatusTagLabel));
            OnPropertyChanged(nameof(HasStatusTag));
            OnPropertyChanged(nameof(ShowSecondaryRow));
            OnPropertyChanged(nameof(LaunchLabel));
        }

        if (previous.IsIsolationEnabled != snapshot.IsIsolationEnabled)
            OnPropertyChanged(nameof(IsAgnosiaManaged));

        if (previous.InteractionAllowed != snapshot.InteractionAllowed)
        {
            OnPropertyChanged(nameof(InteractionAllowed));
            OnPropertyChanged(nameof(InteractionLabel));
        }

        if (previous.IsInternetBlocked != snapshot.IsInternetBlocked)
        {
            InvalidateRiskReport();
            OnPropertyChanged(nameof(IsInternetBlocked));
            OnPropertyChanged(nameof(InternetAccessLabel));
        }

        if (previous.PermissionRiskLevel != snapshot.PermissionRiskLevel)
        {
            _permissionRiskReasons = null;
            OnPropertyChanged(nameof(PermissionRiskLevel));
            OnPropertyChanged(nameof(IsPermissionRiskSafe));
            OnPropertyChanged(nameof(IsPermissionRiskDangerous));
            OnPropertyChanged(nameof(IsPermissionRiskCritical));
            OnPropertyChanged(nameof(ShowPermissionRiskIndicator));
            OnPropertyChanged(nameof(PermissionRiskTooltip));
            OnPropertyChanged(nameof(PermissionRiskSummaryText));
            OnPropertyChanged(nameof(PermissionRiskReasons));
            OnPropertyChanged(nameof(HasPermissionRiskReasons));
            OnPropertyChanged(nameof(ShowPermissionRiskReasons));
        }

        if (previous.PermissionRiskAvailable != snapshot.PermissionRiskAvailable)
        {
            OnPropertyChanged(nameof(IsPermissionRiskSafe));
            OnPropertyChanged(nameof(IsPermissionRiskDangerous));
            OnPropertyChanged(nameof(IsPermissionRiskCritical));
            OnPropertyChanged(nameof(ShowPermissionRiskIndicator));
            OnPropertyChanged(nameof(PermissionRiskTooltip));
            OnPropertyChanged(nameof(PermissionRiskSummaryText));
        }

        if (!StringListsEqual(previous.RiskyPermissions, snapshot.RiskyPermissions))
        {
            _riskyPermissionsText = null;
            _permissionRiskReasons = null;
            OnPropertyChanged(nameof(RiskyPermissions));
            OnPropertyChanged(nameof(HasRiskyPermissions));
            OnPropertyChanged(nameof(RiskyPermissionsText));
            OnPropertyChanged(nameof(PermissionRiskTooltip));
            OnPropertyChanged(nameof(PermissionRiskSummaryText));
            OnPropertyChanged(nameof(PermissionRiskReasons));
            OnPropertyChanged(nameof(HasPermissionRiskReasons));
            OnPropertyChanged(nameof(ShowPermissionRiskReasons));
        }

        if (!StringListsEqual(previous.MatchedPermissionRiskRuleIds, snapshot.MatchedPermissionRiskRuleIds)
            || previous.PermissionRiskScore != snapshot.PermissionRiskScore
            || previous.PermissionRiskRawScore != snapshot.PermissionRiskRawScore
            || previous.PermissionRiskConfidence != snapshot.PermissionRiskConfidence
            || previous.PermissionRiskScoreBreakdown != snapshot.PermissionRiskScoreBreakdown)
        {
            _permissionRiskReasons = null;
            OnPropertyChanged(nameof(MatchedPermissionRiskRuleIds));
            OnPropertyChanged(nameof(PermissionRiskScoreBreakdown));
            OnPropertyChanged(nameof(PermissionRiskTooltip));
            OnPropertyChanged(nameof(PermissionRiskSummaryText));
            OnPropertyChanged(nameof(PermissionRiskReasons));
            OnPropertyChanged(nameof(HasPermissionRiskReasons));
            OnPropertyChanged(nameof(ShowPermissionRiskReasons));
        }

        if (!StringListsEqual(previous.ManifestPermissions, snapshot.ManifestPermissions))
        {
            _manifestPermissionsText = null;
            OnPropertyChanged(nameof(ManifestPermissions));
            OnPropertyChanged(nameof(HasManifestPermissions));
            OnPropertyChanged(nameof(HasPermissionDetails));
            OnPropertyChanged(nameof(ManifestPermissionsText));
        }

        if (!StringListsEqual(previous.RuntimePermissions, snapshot.RuntimePermissions))
        {
            _runtimePermissionsText = null;
            OnPropertyChanged(nameof(RuntimePermissions));
            OnPropertyChanged(nameof(HasRuntimePermissions));
            OnPropertyChanged(nameof(HasPermissionDetails));
            OnPropertyChanged(nameof(CanRevokeRuntimePermissions));
            OnPropertyChanged(nameof(RuntimePermissionsText));
        }

        if (previous.IsSystem != snapshot.IsSystem)
        {
            ResetIcon();
            OnPropertyChanged(nameof(StatusTagLabel));
            OnPropertyChanged(nameof(HasStatusTag));
            OnPropertyChanged(nameof(ShowSecondaryRow));
            OnPropertyChanged(nameof(CanClone));
            OnPropertyChanged(nameof(CanMoveToWork));
            OnPropertyChanged(nameof(CanUninstall));
            OnPropertyChanged(nameof(CanFreeze));
            OnPropertyChanged(nameof(CanToggleInternetAccess));
            OnPropertyChanged(nameof(ShowInternetAccessControl));
            OnPropertyChanged(nameof(ShowPermissionRiskIndicator));
            OnPropertyChanged(nameof(CanRevokeRuntimePermissions));
        }

        if (previous.CanLaunch != snapshot.CanLaunch) OnPropertyChanged(nameof(ShowLaunch));

        if (previous.IsInstalled != snapshot.IsInstalled)
        {
            OnPropertyChanged(nameof(StatusTagLabel));
            OnPropertyChanged(nameof(HasStatusTag));
            OnPropertyChanged(nameof(ShowSecondaryRow));
        }

        NotifyCommandStateChanged(previous);
    }

    internal void NotifyLockdownModuleStateChanged()
    {
        OnPropertyChanged(nameof(ShowInternetAccessControl));
        InvalidateRiskReport();
    }

    internal void NotifyRiskEngineModuleStateChanged()
    {
        if (!ShowRiskSection) CancelRiskRefresh();
        OnPropertyChanged(nameof(ShowRiskSection));
        InvalidateRiskReport();
    }

    internal void RefreshIconBindings()
    {
        if (_disposed || _icon is not null || _iconLoadRequested || ShouldSkipIconLoad(Snapshot)) return;

        // Only realized card bindings read these properties and restart a cancelled
        // request. Do not eagerly queue icons for every item in the catalog.
        OnPropertyChanged(nameof(Icon));
        OnPropertyChanged(nameof(HasIcon));
        OnPropertyChanged(nameof(ShowMonogram));
    }

    public void RequestIconLoad()
    {
        if (_disposed || _iconLoadRequested) return;

        if (ShouldSkipIconLoad(Snapshot))
        {
            _iconLoadRequested = true;
            return;
        }

        _iconLoadRequested = true;
        _iconLoadAttempts++;
        _iconLoadCancellation = new CancellationTokenSource();
        _ = LoadIconAsync(_iconLoadCancellation);
    }

    public void CancelIconLoad()
    {
        if (_icon is not null) return;

        _iconRetryCancellation?.Cancel();
        _iconRetryCancellation = null;
        _iconLoadCancellation?.Cancel();
        _iconLoadCancellation = null;
        _iconLoadRequested = false;
    }

    private async Task LoadIconAsync(CancellationTokenSource iconLoadCancellation)
    {
        Bitmap? decodedIcon = null;
        var iconLoaded = false;
        try
        {
            var iconPng = Snapshot.IconPng is { Length: > 0 } existingIcon
                ? existingIcon
                : await _owner
                    .LoadAppIconPngAsync(Snapshot, iconLoadCancellation.Token)
                    .ConfigureAwait(false);
            if (iconPng is not { Length: > 0 }) return;

            decodedIcon = await Task.Run(
                    () => DecodeIcon(iconPng),
                    iconLoadCancellation.Token)
                .ConfigureAwait(false);
            if (decodedIcon is null) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed || iconLoadCancellation.IsCancellationRequested)
                {
                    decodedIcon.Dispose();
                    decodedIcon = null;
                    return;
                }

                Icon = decodedIcon;
                decodedIcon = null;
                iconLoaded = true;
                _iconLoadAttempts = 0;
                OnPropertyChanged(nameof(HasIcon));
                OnPropertyChanged(nameof(ShowMonogram));
            }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException) when (iconLoadCancellation.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            decodedIcon?.Dispose();
        }
        finally
        {
            if (!iconLoaded && !iconLoadCancellation.IsCancellationRequested)
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_disposed || !ReferenceEquals(_iconLoadCancellation, iconLoadCancellation)) return;
                    _iconLoadRequested = false;
                    QueueIconRetry();
                }, DispatcherPriority.Background);

            iconLoadCancellation.Dispose();
            if (ReferenceEquals(_iconLoadCancellation, iconLoadCancellation)) _iconLoadCancellation = null;
        }
    }

    private void ResetIcon()
    {
        _iconLoadCancellation?.Cancel();
        _iconLoadCancellation = null;
        _iconRetryCancellation?.Cancel();
        _iconRetryCancellation = null;
        _iconLoadRequested = false;
        _iconLoadAttempts = 0;
        Icon = null;
        OnPropertyChanged(nameof(HasIcon));
        OnPropertyChanged(nameof(ShowMonogram));
    }

    private void QueueIconRetry()
    {
        if (_iconLoadAttempts > IconRetryDelays.Length) return;

        _iconRetryCancellation?.Cancel();
        _iconRetryCancellation = new CancellationTokenSource();
        var delay = IconRetryDelays[_iconLoadAttempts - 1];
        _ = RetryIconLoadAsync(delay, _iconRetryCancellation);
    }

    private async Task RetryIconLoadAsync(TimeSpan delay, CancellationTokenSource retryCancellation)
    {
        try
        {
            await Task.Delay(delay, retryCancellation.Token).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!_disposed && ReferenceEquals(_iconRetryCancellation, retryCancellation))
                    _iconRetryCancellation = null;

                if (!_disposed && _icon is null && !_iconLoadRequested)
                    RequestIconLoad();
            }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException) when (retryCancellation.IsCancellationRequested)
        {
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ReferenceEquals(_iconRetryCancellation, retryCancellation))
                    _iconRetryCancellation = null;
            }, DispatcherPriority.Background);
            retryCancellation.Dispose();
        }
    }

    private void NotifyCommandStateChanged(AppSnapshot previous)
    {
        // Command getters create the commands. Avoid materializing them on routine catalog refreshes.
        // Profile never changes, so commands depending only on ShowWorkControls need no notification.
        if (previous.IsSystem != Snapshot.IsSystem)
        {
            CloneCommand.NotifyCanExecuteChanged();
            MoveToWorkCommand.NotifyCanExecuteChanged();
            UninstallCommand.NotifyCanExecuteChanged();
            ToggleFrozenCommand.NotifyCanExecuteChanged();
            ForceFreezeCommand.NotifyCanExecuteChanged();
            ToggleInternetAccessCommand.NotifyCanExecuteChanged();
        }

        if (previous.CanLaunch != Snapshot.CanLaunch) LaunchCommand.NotifyCanExecuteChanged();
        if (AppItemPresentation.CanRevokeRuntimePermissions(previous, previous.RuntimePermissions is { Count: > 0 })
            != CanRevokeRuntimePermissions)
            RevokeRuntimePermissionsCommand.NotifyCanExecuteChanged();
    }

    private static bool ByteArraysEqual(byte[]? left, byte[]? right)
    {
        if (ReferenceEquals(left, right)) return true;

        if (left is null || right is null || left.Length != right.Length) return false;

        return left.AsSpan().SequenceEqual(right);
    }

    private static bool StringListsEqual(IReadOnlyList<string>? left, IReadOnlyList<string>? right)
    {
        if (ReferenceEquals(left, right)) return true;

        var leftCount = left?.Count ?? 0;
        if (leftCount != (right?.Count ?? 0)) return false;

        for (var index = 0; index < leftCount; index++)
        {
            if (!string.Equals(left![index], right![index], StringComparison.Ordinal)) return false;
        }

        return true;
    }

    private string[] GetPermissionRiskReasons()
    {
        return _permissionRiskReasons ??= AppPermissionRiskTextFormatter.BuildRiskReasons(
            PermissionRiskLevel,
            RiskyPermissions,
            PermissionRiskScoreBreakdown,
            MatchedPermissionRiskRuleIds);
    }

    private static Bitmap? DecodeIcon(byte[]? iconPng)
    {
        if (iconPng is not { Length: > 0 }) return null;

        try
        {
            using var stream = new MemoryStream(iconPng);
            return new Bitmap(stream);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool ShouldSkipIconLoad(AppSnapshot snapshot)
    {
        return snapshot.IsSystem;
    }
}
