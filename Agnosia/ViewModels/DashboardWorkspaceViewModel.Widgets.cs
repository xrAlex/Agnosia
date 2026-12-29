using System.Collections.ObjectModel;
using Agnosia.Models;
using Agnosia.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Agnosia.ViewModels;

public partial class DashboardWorkspaceViewModel
{
    private readonly Dictionary<int, WidgetSettingsViewModel> _widgetDrafts = [];
    private int _widgetLoadGeneration;
    private long _widgetProfileSerial = -1;
    private string? _pendingWidgetApp;
    private WidgetKind? _requestedKind;

    private bool TryNavigateFromWidget()
    {
        if (!_initialized || !OnboardingCompleted || !HasLoadedSnapshot ||
            _settingsService is not IWidgetPlatformService service || service.TakeWidgetNavigation() is not { } request)
            return false;
        _pendingWidgetApp = request.FailedPackage;
        if (!IsDashboardVisible || IsWorkProfileRecoveryVisible) return true;
        if (_pendingWidgetApp is null)
        {
            if (CanOpenSettingsSection) SelectedSection = DashboardSection.Settings;
            _ = OpenWidgetSettingsAsync(request.WidgetId);
        }
        else
        {
            if (IsWidgetSettingsOpen) CloseWidgetSettings();
            if (WorkProfileAvailable) SelectedProfile = ProfileKind.Work;
            SelectedSection = DashboardSection.Apps;
            if (HasLoadedInventory) OpenPendingWidgetApp(inventoryRefreshed: false);
        }
        return true;
    }

    private void OpenPendingWidgetApp(bool inventoryRefreshed)
    {
        // A resumed dashboard can still show the frozen state from before the widget launch.
        // Only a new inventory can confirm that a retry has since succeeded.
        if (inventoryRefreshed && SelectedApp is { OperationFeedback: "WidgetFreezeFailed" } resolved
            && (resolved.IsHidden || !resolved.IsAgnosiaManaged))
            resolved.SetOperationFeedback(null);
        if (_pendingWidgetApp is not { } package) return;
        var app = _workApps.FirstOrDefault(a => a.PackageName == package);
        if (app is not null || inventoryRefreshed) _pendingWidgetApp = null;
        if (app is null) return;
        OpenAppControl(app);
        if (!inventoryRefreshed || app is { IsHidden: false, IsAgnosiaManaged: true })
            app.SetOperationFeedback("WidgetFreezeFailed");
    }

    public ObservableCollection<WidgetInstanceViewModel> WidgetInstances { get; } = [];

    [ObservableProperty] private bool _isWidgetSettingsOpen;
    [ObservableProperty] private bool _isAddingWidget;
    [ObservableProperty] private bool _isWidgetBusy;
    [ObservableProperty] private bool _canPinWidgets;
    [ObservableProperty] private bool _widgetProfileAvailable;
    [ObservableProperty] private string _widgetFeedback = string.Empty;
    [ObservableProperty] private WidgetInstanceViewModel? _selectedWidget;
    [ObservableProperty] private WidgetSettingsViewModel? _widgetEditor;

    public bool HasWidgetEditor => WidgetEditor is not null;
    public bool HasWidgetFeedback => !string.IsNullOrWhiteSpace(WidgetFeedback);
    public bool ShowWidgetFooter => IsWidgetBusy || HasWidgetFeedback || HasWidgetEditor;
    public bool HasWidgetInstances => WidgetInstances.Count > 0;
    public bool IsFreezeWidgetSelected => SelectedWidget?.Kind == WidgetKind.FreezeAll;
    public bool CanRequestWidgets => CanPinWidgets && !IsWidgetBusy;
    partial void OnCanPinWidgetsChanged(bool value) => OnPropertyChanged(nameof(CanRequestWidgets));
    partial void OnIsWidgetBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRequestWidgets));
        OnPropertyChanged(nameof(ShowWidgetFooter));
    }

    partial void OnWidgetFeedbackChanged(string value)
    {
        OnPropertyChanged(nameof(HasWidgetFeedback));
        OnPropertyChanged(nameof(ShowWidgetFooter));
    }

    partial void OnWidgetEditorChanged(WidgetSettingsViewModel? value)
    {
        OnPropertyChanged(nameof(HasWidgetEditor));
        OnPropertyChanged(nameof(ShowWidgetFooter));
        BindWidgetAppItems();
    }

    private void BindWidgetAppItems()
    {
        if (WidgetEditor is null) return;
        var catalog = _workApps.ToDictionary(app => app.PackageName, StringComparer.Ordinal);
        foreach (var choice in WidgetEditor.Apps) choice.App = catalog.GetValueOrDefault(choice.PackageName);
    }

    [RelayCommand]
    private void ToggleWidgetAddition() => IsAddingWidget = !IsAddingWidget;

    partial void OnSelectedWidgetChanged(WidgetInstanceViewModel? value)
    {
        WidgetFeedback = string.Empty;
        WidgetEditor = value is not null && _widgetDrafts.TryGetValue(value.Id, out var draft) ? draft : null;
        OnPropertyChanged(nameof(IsFreezeWidgetSelected));
    }

    [RelayCommand]
    private Task OpenWidgetSettingsAsync() => OpenWidgetSettingsAsync(null);

    internal async Task OpenWidgetSettingsAsync(int? widgetId)
    {
        if (!IsWidgetSettingsOpen)
        {
            IsAddingWidget = false;
            _widgetDrafts.Clear();
            WidgetInstances.Clear();
            OnPropertyChanged(nameof(HasWidgetInstances));
            SelectedWidget = null;
            WidgetFeedback = string.Empty;
            IsWidgetSettingsOpen = true;
        }
        await LoadWidgetSettingsAsync(widgetId);
    }

    [RelayCommand]
    internal void CloseWidgetSettings()
    {
        ++_widgetLoadGeneration;
        IsWidgetSettingsOpen = false;
        _widgetProfileSerial = -1;
        _requestedKind = null;
        IsWidgetBusy = false;
        SelectedWidget = null;
        WidgetEditor = null;
        _widgetDrafts.Clear();
        WidgetInstances.Clear();
    }

    [RelayCommand]
    private Task RefreshWidgetSettingsAsync() => IsWidgetBusy ? Task.CompletedTask : LoadWidgetSettingsAsync(null);

    internal void ResumeWidgetSettings()
    {
        if (IsWidgetSettingsOpen && !IsWidgetBusy) _ = LoadWidgetSettingsAsync(null);
    }

    private async Task LoadWidgetSettingsAsync(int? requestedId)
    {
        if (_settingsService is not IWidgetPlatformService service)
        {
            WidgetFeedback = "Виджеты недоступны на этой платформе.";
            return;
        }
        var generation = ++_widgetLoadGeneration;
        IsWidgetBusy = true;
        try
        {
            var snapshot = await service.LoadWidgetEditorAsync();
            if (generation != _widgetLoadGeneration || !IsWidgetSettingsOpen) return;
            CanPinWidgets = snapshot.CanPin;
            WidgetProfileAvailable = snapshot.ProfileAvailable;
            if (_widgetProfileSerial != snapshot.ProfileSerial)
            {
                _widgetDrafts.Clear();
                _widgetProfileSerial = snapshot.ProfileSerial;
            }
            var selectedId = requestedId ?? SelectedWidget?.Id;
            if (_requestedKind is { } requestedKind && snapshot.Widgets.FirstOrDefault(widget =>
                    widget.Kind == requestedKind && WidgetInstances.All(previous => previous.Id != widget.Id)) is { } added)
            {
                selectedId = added.Id;
                IsAddingWidget = false;
                _requestedKind = null;
            }
            var ids = snapshot.Widgets.Select(w => w.Id).ToHashSet();
            foreach (var id in _widgetDrafts.Keys.Where(id => !ids.Contains(id)).ToArray())
                _widgetDrafts.Remove(id);
            foreach (var widget in snapshot.Widgets.Where(w => w.Kind != WidgetKind.FreezeAll))
            {
                if (_widgetDrafts.TryGetValue(widget.Id, out var draft))
                    draft.UpdateChoices(snapshot.Apps, draft.Capture().Packages, snapshot.CatalogComplete);
                else
                    _widgetDrafts[widget.Id] = new WidgetSettingsViewModel(widget.Kind, widget.Settings,
                        snapshot.Apps, snapshot.CatalogComplete);
            }
            WidgetInstances.Clear();
            foreach (var widget in snapshot.Widgets.OrderBy(w => w.Id)) WidgetInstances.Add(new(widget, snapshot.Apps));
            OnPropertyChanged(nameof(HasWidgetInstances));
            SelectedWidget = WidgetInstances.FirstOrDefault(w => w.Id == selectedId)
                ?? WidgetInstances.FirstOrDefault();
            if (!HasWidgetInstances) IsAddingWidget = true;
            else if (requestedId is not null) IsAddingWidget = false;
            BindWidgetAppItems();
            WidgetFeedback = string.Empty;
        }
        catch (Exception)
        {
            if (generation == _widgetLoadGeneration) WidgetFeedback = "Не удалось загрузить виджеты. Повторите попытку.";
        }
        finally { if (generation == _widgetLoadGeneration) IsWidgetBusy = false; }
    }

    [RelayCommand]
    private async Task SaveWidgetSettingsAsync()
    {
        if (IsWidgetBusy || SelectedWidget is null || WidgetEditor is null
            || _settingsService is not IWidgetPlatformService service) return;
        if (!WidgetEditor.IsValid)
        {
            WidgetFeedback = "Выберите одно приложение.";
            return;
        }
        var id = SelectedWidget.Id;
        var editor = WidgetEditor;
        var settings = editor.Capture();
        var generation = _widgetLoadGeneration;
        IsWidgetBusy = true;
        try
        {
            var result = await service.SaveWidgetSettingsAsync(id, _widgetProfileSerial, settings);
            if (generation == _widgetLoadGeneration)
            {
                if (result.Succeeded)
                {
                    var old = WidgetInstances.FirstOrDefault(w => w.Id == id);
                    if (old is not null)
                    {
                        var updated = new WidgetInstanceViewModel(old.Instance with { Settings = settings },
                            editor.Apps.Select(a => new WidgetAppChoice(a.PackageName, a.Label, a.IsIsolated)));
                        var index = WidgetInstances.IndexOf(old);
                        var selected = SelectedWidget?.Id == id;
                        WidgetInstances[index] = updated;
                        if (selected) SelectedWidget = updated;
                    }
                }
                WidgetFeedback = result.Succeeded ? "Настройки сохранены." : result.Message;
            }
        }
        catch (Exception)
        {
            if (generation == _widgetLoadGeneration) WidgetFeedback = "Не удалось сохранить настройки.";
        }
        finally { if (generation == _widgetLoadGeneration) IsWidgetBusy = false; }
    }

    [RelayCommand]
    private async Task RequestWidgetAsync(WidgetKind kind)
    {
        if (IsWidgetBusy || _settingsService is not IWidgetPlatformService service) return;
        var generation = _widgetLoadGeneration;
        IsWidgetBusy = true;
        try
        {
            var result = await service.RequestWidgetAsync(kind);
            if (generation == _widgetLoadGeneration)
            {
                _requestedKind = result.Succeeded ? kind : null;
                WidgetFeedback = result.Succeeded ? "После добавления виджета обновите список." : result.Message;
            }
        }
        catch (Exception)
        {
            if (generation == _widgetLoadGeneration) WidgetFeedback = "Не удалось добавить виджет.";
        }
        finally { if (generation == _widgetLoadGeneration) IsWidgetBusy = false; }
    }

    public WidgetKind AppsWidgetKind => WidgetKind.Apps;
    public WidgetKind SingleWidgetKind => WidgetKind.Single;
    public WidgetKind FreezeWidgetKind => WidgetKind.FreezeAll;
}
