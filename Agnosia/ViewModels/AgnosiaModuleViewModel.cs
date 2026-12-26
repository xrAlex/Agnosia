using System.Collections.ObjectModel;
using Agnosia.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Agnosia.ViewModels;

public sealed partial class AgnosiaModuleViewModel : ObservableObject
{
    private readonly DashboardWorkspaceViewModel _owner;
    private readonly ObservableCollection<AgnosiaModuleRequirementViewModel> _requirements = [];

    public AgnosiaModuleViewModel(DashboardWorkspaceViewModel owner, AgnosiaModuleSnapshot snapshot)
    {
        _owner = owner;
        Requirements = new ReadOnlyObservableCollection<AgnosiaModuleRequirementViewModel>(_requirements);
        ApplySnapshot(snapshot);
    }

    public AgnosiaModuleKind Kind { get; private set; }

    public string Title { get; private set; } = string.Empty;

    public string ShortDescription { get; private set; } = string.Empty;

    public string FullDescription { get; private set; } = string.Empty;

    public bool IsEnabled { get; private set; }

    public bool IsDisabled => !IsEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOperationFeedback))]
    public partial string? OperationFeedback { get; private set; }

    public bool HasOperationFeedback => !string.IsNullOrWhiteSpace(OperationFeedback);

    internal void SetOperationFeedback(string? message) => OperationFeedback = message;

    public AgnosiaModuleState State { get; private set; }

    public string StatusText { get; private set; } = string.Empty;

    public bool IsStatusTagVisible =>
        State is AgnosiaModuleState.PartiallyEnabled or AgnosiaModuleState.Unavailable;

    public bool CanToggle { get; private set; }

    public bool IsFileShuttle => Kind == AgnosiaModuleKind.FileShuttle;

    public bool IsLockdown => Kind == AgnosiaModuleKind.Lockdown;

    public bool IsVpnGuard => Kind == AgnosiaModuleKind.VpnGuard;

    public bool IsRiskEngine => Kind == AgnosiaModuleKind.RiskEngine;

    public bool CanOpenDocumentsUi => IsFileShuttle && State == AgnosiaModuleState.Enabled;

    public bool HasRequirements => _requirements.Count > 0;

    public bool HasMissingRequirements => _requirements.Any(requirement => !requirement.IsSatisfied);

    public bool EnableVpnAfterWorkFreeze => _owner.EnableVpnAfterWorkFreeze;

    [RelayCommand]
    private Task ToggleVpnAutoRestoreAsync() =>
        IsVpnGuard ? _owner.SetVpnAutoRestoreAsync(this, !EnableVpnAfterWorkFreeze) : Task.CompletedTask;

    public IReadOnlyList<VpnAutomationClientOptionViewModel> VpnAfterFreezeClientOptions =>
        _owner.VpnAfterFreezeClientOptions;

    public bool IsToggleOnlyVpnAfterFreezeWarningVisible => _owner.IsToggleOnlyVpnAfterFreezeWarningVisible;

    public bool IsTunguskaAutomationTokenVisible => _owner.IsTunguskaAutomationTokenVisible;

    public bool IsWgTunnelSettingsVisible => _owner.IsWgTunnelSettingsVisible;

    public string? VpnClientSetupHint
    {
        get
        {
            if (!EnableVpnAfterWorkFreeze) return null;
            if (_owner.IsVpnAfterFreezeClientSelected(VpnAutomationClientKind.Throne))
                return "В Throne выберите режим VPN и нужный профиль. Подключитесь вручную и подтвердите системный запрос Android.";
            if (_owner.IsVpnAfterFreezeClientSelected(VpnAutomationClientKind.RawlineMobile))
                return "В RawlineMobile выберите профиль и подключите VPN вручную. «ОК» разрешает включение один раз. «Всегда разрешать» даёт это право и другим приложениям. При отказе включите VPN вручную.";
            return null;
        }
    }

    public string WgTunnelKey
    {
        get => _owner.WgTunnelKey;
        set => _owner.WgTunnelKey = value;
    }

    public string WgTunnelName
    {
        get => _owner.WgTunnelName;
        set => _owner.WgTunnelName = value;
    }

    public string TunguskaAutomationToken
    {
        get => _owner.TunguskaAutomationToken;
        set => _owner.TunguskaAutomationToken = value;
    }

    public ReadOnlyObservableCollection<AgnosiaModuleRequirementViewModel> Requirements { get; }

    public void ApplySnapshot(AgnosiaModuleSnapshot snapshot)
    {
        Kind = snapshot.Kind;
        Title = snapshot.Title;
        ShortDescription = snapshot.ShortDescription;
        FullDescription = snapshot.FullDescription;
        IsEnabled = snapshot.IsEnabled;
        State = snapshot.State;
        StatusText = snapshot.StatusText;
        CanToggle = snapshot.CanSetEnabled;

        _requirements.Clear();
        foreach (var requirement in snapshot.Requirements)
            if (requirement.PermissionKind != PermissionKind.WorkProfile)
                _requirements.Add(new AgnosiaModuleRequirementViewModel(_owner, requirement));

        OnPropertyChanged(string.Empty);
        ToggleEnabledCommand.NotifyCanExecuteChanged();
        OpenDocumentsUiCommand.NotifyCanExecuteChanged();
        PinFileShuttleShortcutCommand.NotifyCanExecuteChanged();
    }

    internal void NotifyVpnSettingsChanged()
    {
        if (!IsVpnGuard) return;

        OnPropertyChanged(nameof(EnableVpnAfterWorkFreeze));
        OnPropertyChanged(nameof(IsToggleOnlyVpnAfterFreezeWarningVisible));
        OnPropertyChanged(nameof(IsTunguskaAutomationTokenVisible));
        OnPropertyChanged(nameof(TunguskaAutomationToken));
        OnPropertyChanged(nameof(IsWgTunnelSettingsVisible));
        OnPropertyChanged(nameof(VpnClientSetupHint));
        OnPropertyChanged(nameof(WgTunnelKey));
        OnPropertyChanged(nameof(WgTunnelName));
    }

    [RelayCommand]
    private void Open()
    {
        _owner.OpenModuleDetails(this);
    }

    [RelayCommand]
    private void Close()
    {
        _owner.CloseModuleDetailsCore();
    }

    [RelayCommand(CanExecute = nameof(CanToggle))]
    private Task ToggleEnabledAsync()
    {
        return !CanToggle ? Task.CompletedTask : _owner.SetModuleEnabledAsync(this, !IsEnabled);
    }

    [RelayCommand(CanExecute = nameof(CanOpenDocumentsUi))]
    private Task OpenDocumentsUiAsync()
    {
        if (!CanOpenDocumentsUi) return Task.CompletedTask;

        return _owner.OpenDocumentsUiFromModuleAsync(this);
    }

    [RelayCommand(CanExecute = nameof(CanOpenDocumentsUi))]
    private Task PinFileShuttleShortcutAsync() =>
        CanOpenDocumentsUi ? _owner.PinFileShuttleShortcutAsync(this) : Task.CompletedTask;
}
