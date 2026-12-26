using Agnosia.Models;
using CommunityToolkit.Mvvm.Input;

namespace Agnosia.ViewModels;

public sealed partial class PermissionItemViewModel
{
    private readonly DashboardWorkspaceViewModel _owner;

    public PermissionItemViewModel(DashboardWorkspaceViewModel owner, PermissionSnapshot snapshot)
    {
        _owner = owner;
        Snapshot = snapshot;
        RestrictedSettingsHelp = new RestrictedPermissionHelpViewModel(
            owner, IsUnavailable ? null : snapshot.Kind, snapshot.IsGranted, snapshot.CanRequest);
    }

    private PermissionSnapshot Snapshot { get; }

    public PermissionKind Kind => Snapshot.Kind;

    public RestrictedPermissionHelpViewModel RestrictedSettingsHelp { get; }

    public string Title => Snapshot.Title;

    public string ProfileLabel => Snapshot.ProfileLabel;

    public string Description => IsUnavailable ? PermissionCatalog.WorkProfileUnavailableDescription : Snapshot.Description;

    public bool IsGranted => Snapshot.IsGranted;

    public bool IsUnavailable => PermissionCatalog.IsWorkPermissionUnavailable(Kind, IsGranted, Snapshot.CanRequest);

    public bool CanRequest => Snapshot.CanRequest && !Snapshot.IsGranted;

    public string StatusLabel => IsGranted ? Snapshot.GrantedLabel : IsUnavailable ? "Unavailable" : "ActionRequired";

    public string RequestLabel => Snapshot.IsGranted ? Snapshot.GrantedLabel : Snapshot.RequestLabel;


    [RelayCommand(CanExecute = nameof(CanRequest))]
    private Task RequestAsync() => _owner.RequestPermissionAsync(this);

}
