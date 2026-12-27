using Agnosia.Infrastructure;
using Agnosia.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Agnosia.ViewModels;

public partial class DashboardWorkspaceViewModel
{
    private bool _settingsSyncPending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSettingsSaveError))]
    public partial string SettingsSaveErrorMessage { get; private set; } = string.Empty;

    public bool HasSettingsSaveError => SettingsSaveErrorMessage.Length > 0;

    partial void OnSelectedThemeChanged(AppThemeKind value)
    {
        if (!_isApplyingSnapshot) AppThemeManager.Apply(value);

        _settingsSaveCoordinator.Queue(nameof(SelectedTheme));
    }

    partial void OnLoggingEnabledChanged(bool value)
    {
        if (!value)
        {
            IsLogWindowOpen = false;
            ClearDisplayedLogs();
        }

        _settingsSaveCoordinator.Queue(nameof(LoggingEnabled));
    }

    partial void OnShowAllAppsChanged(bool value) => _settingsSaveCoordinator.Queue(nameof(ShowAllApps));

    partial void OnAllowSharingToPersonalProfileChanged(bool value) =>
        _settingsSaveCoordinator.Queue(nameof(AllowSharingToPersonalProfile));

    partial void OnSelectedCommandTransportChanged(CommandTransportPreference value)
    {
        _settingsService.SetCommandTransportPreference(value);
        _settingsSaveCoordinator.Queue(nameof(SelectedCommandTransport));
    }

    partial void OnDisableVpnBeforeWorkLaunchChanged(bool value) =>
        _settingsSaveCoordinator.Queue(nameof(DisableVpnBeforeWorkLaunch));

    partial void OnCrossProfileFileShuttleEnabledChanged(bool value) =>
        _settingsSaveCoordinator.Queue(nameof(CrossProfileFileShuttleEnabled));

    partial void OnEnableVpnAfterWorkFreezeChanged(bool value) => SelectedModule?.NotifyVpnSettingsChanged();

    partial void OnVpnAfterWorkFreezeClientChanged(VpnAutomationClientKind value)
    {
        foreach (var option in VpnAfterFreezeClientOptions) option.NotifySelectionChanged();
        SelectedModule?.NotifyVpnSettingsChanged();

        _settingsSaveCoordinator.Queue(nameof(VpnAfterWorkFreezeClient));
    }

    partial void OnTunguskaAutomationTokenChanged(string value)
    {
        SelectedModule?.NotifyVpnSettingsChanged();
        _settingsSaveCoordinator.Queue(nameof(TunguskaAutomationToken));
    }

    partial void OnWgTunnelKeyChanged(string value)
    {
        SelectedModule?.NotifyVpnSettingsChanged();
        _settingsSaveCoordinator.Queue(nameof(WgTunnelKey));
    }

    partial void OnWgTunnelNameChanged(string value)
    {
        SelectedModule?.NotifyVpnSettingsChanged();
        _settingsSaveCoordinator.Queue(nameof(WgTunnelName));
    }

    private AppSettingsSnapshot CaptureSettingsSnapshot()
    {
        return new AppSettingsSnapshot(
            ShowAllApps,
            DisableVpnBeforeWorkLaunch,
            CrossProfileFileShuttleEnabled,
            LoggingEnabled,
            SelectedTheme,
            EnableVpnAfterWorkFreeze,
            VpnAfterWorkFreezeClient,
            TunguskaAutomationToken,
            SelectedCommandTransport,
            WgTunnelKey,
            WgTunnelName,
            AllowSharingToPersonalProfile);
    }

    private void ApplyLoadedSettings(DashboardSnapshot snapshot, int versionAtRead)
    {
        var settings = snapshot.Settings;
        // Only a confirmed retry that started after this save can dismiss a sync warning.
        // A refresh cannot repair a failed local write.
        if (_settingsSyncPending && snapshot.WorkProfileSettingsSynchronized
            && versionAtRead == _settingsSaveCoordinator.CompletedVersion)
        {
            _settingsSyncPending = false;
            SettingsSaveErrorMessage = string.Empty;
        }

        // A module may independently change a different field while a user edit is queued.
        bool CanApply(string property) => _settingsSaveCoordinator.CanApply(property, versionAtRead);

        if (CanApply(nameof(ShowAllApps))) ShowAllApps = settings.ShowAllApps;
        if (CanApply(nameof(AllowSharingToPersonalProfile)))
            AllowSharingToPersonalProfile = settings.AllowSharingToPersonalProfile;
        if (CanApply(nameof(DisableVpnBeforeWorkLaunch))) DisableVpnBeforeWorkLaunch = settings.DisableVpnBeforeWorkLaunch;
        if (CanApply(nameof(CrossProfileFileShuttleEnabled)))
            CrossProfileFileShuttleEnabled = settings.CrossProfileFileShuttleEnabled;
        if (CanApply(nameof(EnableVpnAfterWorkFreeze))) EnableVpnAfterWorkFreeze = settings.EnableVpnAfterWorkFreeze;
        if (CanApply(nameof(VpnAfterWorkFreezeClient))) VpnAfterWorkFreezeClient = settings.VpnAfterWorkFreezeClient;
        if (CanApply(nameof(TunguskaAutomationToken))) TunguskaAutomationToken = settings.TunguskaAutomationToken;
        if (CanApply(nameof(WgTunnelKey))) WgTunnelKey = settings.WgTunnelKey;
        if (CanApply(nameof(WgTunnelName))) WgTunnelName = settings.WgTunnelName;
        if (CanApply(nameof(LoggingEnabled))) LoggingEnabled = settings.LoggingEnabled;
        if (CanApply(nameof(SelectedCommandTransport))) SelectedCommandTransport = settings.CommandTransport;
        if (CanApply(nameof(SelectedTheme))) SelectedTheme = settings.Theme;
        _settingsSaveCoordinator.SetLoadedShowAllApps(settings.ShowAllApps);
    }

    internal bool IsVpnAfterFreezeClientSelected(VpnAutomationClientKind kind)
    {
        return VpnAfterWorkFreezeClient == kind;
    }

    internal void SelectVpnAfterFreezeClient(VpnAutomationClientKind kind)
    {
        VpnAfterWorkFreezeClient = kind;
    }

    private VpnAutomationClientOptionViewModel[] CreateVpnAfterFreezeClientOptions()
    {
        return
        [
            new VpnAutomationClientOptionViewModel(this, VpnAutomationClientKind.FlClash, "FlClash"),
            new VpnAutomationClientOptionViewModel(this, VpnAutomationClientKind.FlClashX, "FlClashX"),
            new VpnAutomationClientOptionViewModel(this, VpnAutomationClientKind.ClashMeta, "Clash Meta"),
            new VpnAutomationClientOptionViewModel(this, VpnAutomationClientKind.Happ, "Happ"),
            new VpnAutomationClientOptionViewModel(this, VpnAutomationClientKind.Tunguska, "Tunguska"),
            new VpnAutomationClientOptionViewModel(this, VpnAutomationClientKind.Incy, "INCY"),
            new VpnAutomationClientOptionViewModel(this, VpnAutomationClientKind.Exclave, "Exclave"),
            new VpnAutomationClientOptionViewModel(this, VpnAutomationClientKind.Husi, "husi"),
            new VpnAutomationClientOptionViewModel(this, VpnAutomationClientKind.NekoBoxPlus, "NekoBox+"),
            new VpnAutomationClientOptionViewModel(this, VpnAutomationClientKind.V2RayNg, "v2rayNG"),
            new VpnAutomationClientOptionViewModel(this, VpnAutomationClientKind.OlcNg, "olcng"),
            new VpnAutomationClientOptionViewModel(this, VpnAutomationClientKind.V2RayTun, "v2RayTun"),
            new VpnAutomationClientOptionViewModel(this, VpnAutomationClientKind.LxBox, "L×Box"),
            new VpnAutomationClientOptionViewModel(this, VpnAutomationClientKind.Karing, "Karing"),
            new VpnAutomationClientOptionViewModel(this, VpnAutomationClientKind.WgTunnel, "WG Tunnel"),
            new VpnAutomationClientOptionViewModel(this, VpnAutomationClientKind.Throne, "Throne"),
            new VpnAutomationClientOptionViewModel(this, VpnAutomationClientKind.RawlineMobile, "RawlineMobile")
        ];
    }

    private void SetSettingsSaveStatus(SettingsSaveStatus status, string? message)
    {
        StatusIsError = status is SettingsSaveStatus.Failed or SettingsSaveStatus.SynchronizationPending;
        if (!string.IsNullOrWhiteSpace(message)) StatusMessage = message;
        if (status == SettingsSaveStatus.Starting) return;

        _settingsSyncPending = status == SettingsSaveStatus.SynchronizationPending;
        if (status == SettingsSaveStatus.Succeeded)
            SettingsSaveErrorMessage = string.Empty;
        else
            SettingsSaveErrorMessage = message switch
            {
                "SettingsApplyFailed" => "Не удалось применить настройки.",
                "SettingsSaveFailed" => "Не удалось сохранить настройки.",
                "SettingsQueueFailed" => "Не удалось обработать очередь сохранения настроек.",
                _ => message ?? "Не удалось сохранить настройки."
            };
    }
}
