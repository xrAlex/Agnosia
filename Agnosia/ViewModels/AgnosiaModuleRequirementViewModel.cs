using Agnosia.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Agnosia.ViewModels;

public sealed partial class AgnosiaModuleRequirementViewModel(
    DashboardWorkspaceViewModel owner,
    AgnosiaModuleRequirement snapshot) : ObservableObject
{
    public RestrictedPermissionHelpViewModel RestrictedSettingsHelp { get; } =
        new(owner, snapshot.IsWorkPermissionUnavailable ? null : snapshot.PermissionKind,
            snapshot.IsSatisfied, snapshot.CanRequest);

    public string Title => snapshot.Title;

    public string Description => snapshot.IsWorkPermissionUnavailable
        ? PermissionCatalog.WorkProfileUnavailableDescription
        : snapshot.Description;

    public bool IsSatisfied => snapshot.IsSatisfied;

    public PermissionKind? PermissionKind => snapshot.PermissionKind;

    public string StatusLabel => IsSatisfied ? "Готово" : snapshot.IsWorkPermissionUnavailable ? "Недоступно" : "Нужно действие";

    public string ActionLabel =>
        string.IsNullOrWhiteSpace(snapshot.ActionLabel) ? "Открыть" : snapshot.ActionLabel;

    public bool CanRequest => snapshot.CanRequest;

    [RelayCommand(CanExecute = nameof(CanRequest))]
    private Task RequestAsync()
    {
        return owner.RequestModuleRequirementAsync(this);
    }
}
