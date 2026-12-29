using System.Collections.ObjectModel;
using System.ComponentModel;
using Agnosia.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Agnosia.ViewModels;

public sealed partial class WidgetSettingsViewModel : ObservableObject
{
    private bool _updating;

    public ObservableCollection<WidgetAppChoiceViewModel> Apps { get; } = [];
    public string[] ContentOptions { get; } = ["Все", "Изолированные", "Выбранные"];
    public string[] OrderOptions { get; } = ["По алфавиту", "Вручную"];
    public string[] BackgroundOptions { get; } = ["Тёмный", "Светлый", "Прозрачный"];
    public string[] IconSizeOptions { get; } = ["Маленький", "Обычный", "Крупный"];
    public bool IsSingle { get; }
    public bool IsNotSingle => !IsSingle;

    [ObservableProperty] private int _contentIndex;
    [ObservableProperty] private int _orderIndex;
    [ObservableProperty] private int _backgroundIndex;
    [ObservableProperty] private int _iconSizeIndex;
    [ObservableProperty] private double _transparency;
    [ObservableProperty] private bool _showLabels;
    [ObservableProperty] private bool _showStatus;
    [ObservableProperty] private bool _autoAdd;
    [ObservableProperty] private string _search = string.Empty;

    public bool CanAutoAdd => !IsSingle && ContentIndex != (int)WidgetContent.Selected;
    public bool ShowSelection => IsSingle || ContentIndex == (int)WidgetContent.Selected
        || OrderIndex == (int)WidgetOrder.Manual || !AutoAdd;
    public bool ShowTransparency => BackgroundIndex != (int)WidgetBackground.Transparent;
    public bool ShowSearch => Apps.Count > 8;
    public bool NoMatchingApps => !Apps.Any(a => a.IsVisibleInList);
    public string SelectionHint => IsSingle ? "Выберите одно приложение" :
        OrderIndex == (int)WidgetOrder.Manual ? "Меняйте порядок стрелками" : "Отметьте приложения для виджета";

    public WidgetSettingsViewModel(WidgetKind kind, WidgetSettings settings, IEnumerable<WidgetAppChoice> apps,
        bool catalogComplete = false)
    {
        IsSingle = kind == WidgetKind.Single;
        ContentIndex = IsSingle ? (int)WidgetContent.Selected : (int)settings.Content;
        OrderIndex = (int)settings.Order;
        BackgroundIndex = (int)settings.Background;
        IconSizeIndex = (int)settings.IconSize;
        Transparency = settings.Transparency;
        ShowLabels = settings.ShowLabels;
        ShowStatus = settings.ShowStatus;
        AutoAdd = !IsSingle && ContentIndex != (int)WidgetContent.Selected && settings.AutoAdd;
        UpdateChoices(apps, settings.Packages, catalogComplete);
    }

    partial void OnContentIndexChanged(int value)
    {
        OnPropertyChanged(nameof(CanAutoAdd));
        OnPropertyChanged(nameof(ShowSelection));
        if (!CanAutoAdd) AutoAdd = false;
        if (Apps.Count > 0 && value != (int)WidgetContent.Selected)
            foreach (var app in Apps)
                app.IsSelected = value == (int)WidgetContent.All || app.IsIsolated;
        UpdateChoiceControls();
    }

    partial void OnOrderIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SelectionHint));
        OnPropertyChanged(nameof(ShowSelection));
        if (value == (int)WidgetOrder.Alphabetical) SortAlphabetically();
        UpdateChoiceControls();
    }
    partial void OnAutoAddChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSelection));
        if (value && CanAutoAdd)
            foreach (var app in Apps.Where(IsEligible)) app.IsSelected = true;
        UpdateChoiceControls();
    }
    partial void OnBackgroundIndexChanged(int value) => OnPropertyChanged(nameof(ShowTransparency));
    partial void OnSearchChanged(string value) => UpdateChoiceControls();

    public void UpdateChoices(IEnumerable<WidgetAppChoice> apps, IEnumerable<string> order, bool catalogComplete = false)
    {
        var selected = Apps.Count == 0 ? null : Apps.ToDictionary(a => a.PackageName, a => a.IsSelected, StringComparer.Ordinal);
        var map = apps.GroupBy(a => a.PackageName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var ordered = order.Distinct(StringComparer.Ordinal).Where(name => !catalogComplete || map.ContainsKey(name)).ToArray();
        var included = ordered.ToHashSet(StringComparer.Ordinal);
        // Preserve unavailable selected packages so a temporary profile outage cannot erase a draft.
        foreach (var package in ordered)
            if (!map.ContainsKey(package)) map[package] = new WidgetAppChoice(package, package, false);
        _updating = true;
        try
        {
            foreach (var app in Apps) app.PropertyChanged -= OnChoiceChanged;
            Apps.Clear();
            var alphabetical = map.Values.OrderBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(a => a.PackageName, StringComparer.Ordinal).Select(a => a.PackageName);
            var names = (OrderIndex == (int)WidgetOrder.Manual ? ordered.Concat(alphabetical) : alphabetical)
                .Distinct(StringComparer.Ordinal);
            foreach (var name in names)
            {
                var choice = map[name];
                var eligible = ContentIndex == (int)WidgetContent.All
                    || ContentIndex == (int)WidgetContent.Isolated && choice.IsIsolated;
                var item = new WidgetAppChoiceViewModel(name, choice.Label, choice.IsIsolated)
                {
                    IsSelected = (selected?.GetValueOrDefault(name) ?? included.Contains(name))
                        || AutoAdd && eligible
                };
                item.PropertyChanged += OnChoiceChanged;
                Apps.Add(item);
            }
        }
        finally { _updating = false; }
        OnPropertyChanged(nameof(ShowSearch));
        if (!ShowSearch) Search = string.Empty;
        UpdateChoiceControls();
    }

    private bool IsEligible(WidgetAppChoiceViewModel app) =>
        ContentIndex == (int)WidgetContent.All
        || ContentIndex == (int)WidgetContent.Isolated && app.IsIsolated;

    private void UpdateChoiceControls()
    {
        var filter = Search?.Trim() ?? string.Empty;
        foreach (var app in Apps)
        {
            app.CanSelect = IsSingle || ContentIndex == (int)WidgetContent.Selected || !AutoAdd;
            app.CanMove = !IsSingle && OrderIndex == (int)WidgetOrder.Manual && filter.Length == 0;
            app.IsVisibleInList = (ContentIndex != (int)WidgetContent.Isolated || app.IsIsolated)
                && (filter.Length == 0 || app.Label.Contains(filter, StringComparison.CurrentCultureIgnoreCase)
                    || app.PackageName.Contains(filter, StringComparison.OrdinalIgnoreCase));
        }
        OnPropertyChanged(nameof(NoMatchingApps));
    }

    private void SortAlphabetically()
    {
        var sorted = Apps.OrderBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(a => a.PackageName, StringComparer.Ordinal).ToArray();
        for (var i = 0; i < sorted.Length; i++)
        {
            var old = Apps.IndexOf(sorted[i]);
            if (old != i) Apps.Move(old, i);
        }
    }

    private void OnChoiceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_updating || !IsSingle || args.PropertyName != nameof(WidgetAppChoiceViewModel.IsSelected)
            || sender is not WidgetAppChoiceViewModel { IsSelected: true } selected) return;
        _updating = true;
        try { foreach (var app in Apps) if (app != selected) app.IsSelected = false; }
        finally { _updating = false; }
    }

    [RelayCommand]
    private void MoveUp(WidgetAppChoiceViewModel? app) => Move(app, -1);

    [RelayCommand]
    private void MoveDown(WidgetAppChoiceViewModel? app) => Move(app, 1);

    private void Move(WidgetAppChoiceViewModel? app, int delta)
    {
        if (app is null) return;
        var old = Apps.IndexOf(app);
        var next = old + delta;
        while (next >= 0 && next < Apps.Count && !Apps[next].IsVisibleInList) next += delta;
        if (old >= 0 && next >= 0 && next < Apps.Count) Apps.Move(old, next);
    }

    public WidgetSettings Capture()
    {
        var content = IsSingle ? WidgetContent.Selected : (WidgetContent)ContentIndex;
        var selected = Apps.Where(a => a.IsSelected).Select(a => a.PackageName).ToArray();
        return new WidgetSettings(content, (WidgetOrder)OrderIndex, (WidgetBackground)BackgroundIndex,
            Math.Clamp((int)Math.Round(Transparency), 0, 100), ShowLabels, ShowStatus, (WidgetIconSize)IconSizeIndex,
            CanAutoAdd && AutoAdd, selected);
    }

    public bool IsValid => !IsSingle || Apps.Count(a => a.IsSelected) == 1;
}
