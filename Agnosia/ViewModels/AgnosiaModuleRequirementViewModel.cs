using Agnosia.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Agnosia.ViewModels;

public sealed partial class AgnosiaModuleRequirementViewModel(
    DashboardWorkspaceViewModel owner,
    AgnosiaModuleRequirement snapshot) : ObservableObject
{
    public RestrictedPermissionHelpViewModel RestrictedSettingsHelp { get; } =
        new(owner, snapshot.PermissionKind, snapshot.IsSatisfied, snapshot.CanRequest);

    public string Title => snapshot.Title;

    private bool WorkFilesUnavailable =>
        !IsSatisfied && !CanRequest && PermissionKind == Models.PermissionKind.WorkAllFiles;

    public string Description => WorkFilesUnavailable
        ? "Рабочий профиль недоступен. Включите рабочие приложения в Android и вернитесь в Agnosia."
        : snapshot.Description;

    public bool IsSatisfied => snapshot.IsSatisfied;

    public PermissionKind? PermissionKind => snapshot.PermissionKind;

    public string StatusLabel => IsSatisfied ? "Готово" : WorkFilesUnavailable ? "Недоступно" : "Нужно действие";

    public string ActionLabel =>
        string.IsNullOrWhiteSpace(snapshot.ActionLabel) ? "Открыть" : snapshot.ActionLabel;

    public bool CanRequest => snapshot.CanRequest;

    [RelayCommand(CanExecute = nameof(CanRequest))]
    private Task RequestAsync()
    {
        return owner.RequestModuleRequirementAsync(this);
    }
}
