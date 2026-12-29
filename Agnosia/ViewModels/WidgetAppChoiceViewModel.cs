using CommunityToolkit.Mvvm.ComponentModel;

namespace Agnosia.ViewModels;

public sealed partial class WidgetAppChoiceViewModel(string packageName, string label, bool isolated) : ObservableObject
{
    public string PackageName { get; } = packageName;
    public string Label { get; } = label;
    public bool IsIsolated { get; } = isolated;
    [ObservableProperty] private AppItemViewModel? _app;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _canSelect;
    [ObservableProperty] private bool _canMove;
    [ObservableProperty] private bool _isVisibleInList = true;
}
