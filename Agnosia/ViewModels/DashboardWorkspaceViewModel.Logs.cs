using Agnosia.Models;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Agnosia.ViewModels;

public partial class DashboardWorkspaceViewModel
{
    private int _logGeneration;
    private int _latestLogRead;
    private int _logCopyRequest;
    private bool _clearingLogs;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLogCopyMessage))]
    public partial string LogCopyMessage { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsLogCopyError { get; private set; }

    public bool HasLogCopyMessage => LogCopyMessage.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLogLoadError))]
    public partial string LogLoadErrorMessage { get; set; } = string.Empty;

    public bool HasLogLoadError => LogLoadErrorMessage.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLogClearError))]
    public partial string LogClearErrorMessage { get; private set; } = string.Empty;

    public bool HasLogClearError => LogClearErrorMessage.Length > 0;

    partial void OnIsLogWindowOpenChanged(bool value)
    {
        _logGeneration++;
        ResetLogCopyFeedback();
        LogClearErrorMessage = string.Empty;
        LogLoadErrorMessage = string.Empty;
    }

    [RelayCommand]
    private async Task OpenLogsAsync()
    {
        if (!LoggingEnabled)
            return;

        IsLogWindowOpen = true;
        await ReloadPlatformLogsAsync(true);
    }

    [RelayCommand]
    private void CloseLogs() => IsLogWindowOpen = false;

    internal async Task CopyLogsAsync(Func<string, Task>? copy)
    {
        if (!IsLogWindowOpen) return;
        ResetLogCopyFeedback();
        var request = _logCopyRequest;
        if (copy is null)
        {
            IsLogCopyError = true;
            LogCopyMessage = "Буфер обмена недоступен.";
            return;
        }

        bool failed;
        try
        {
            await copy(LogOutputWithDeviceInfo);
            failed = false;
        }
        catch (Exception)
        {
            failed = true;
        }

        if (!IsLogWindowOpen || request != _logCopyRequest) return;
        IsLogCopyError = failed;
        LogCopyMessage = failed
            ? "Не удалось скопировать журнал."
            : "Журнал скопирован в буфер обмена.";
    }

    private void ResetLogCopyFeedback()
    {
        _logCopyRequest++;
        LogCopyMessage = string.Empty;
        IsLogCopyError = false;
    }

    [RelayCommand]
    private async Task ClearLogsAsync()
    {
        const string fallback = "Не удалось полностью очистить журнал. Повторите попытку, когда рабочий профиль доступен.";
        _clearingLogs = true;
        ResetLogCopyFeedback();
        LogClearErrorMessage = string.Empty;
        LogLoadErrorMessage = string.Empty;
        ClearDisplayedLogs();
        var generation = _logGeneration;
        OperationResult result;
        try
        {
            result = await Task.Run(() => _platformEventLogReader.ClearRecentLogsAsync());
        }
        catch (Exception)
        {
            result = OperationResult.Failure(fallback);
        }
        finally
        {
            _clearingLogs = false;
        }

        if (generation == _logGeneration && !result.Succeeded)
            StatusMessage = LogClearErrorMessage = string.IsNullOrWhiteSpace(result.Message) ? fallback : result.Message;

        // A partial clear can leave entries in either archive. A reopened log also missed its initial load.
        if (!result.Succeeded || generation != _logGeneration) await ReloadPlatformLogsAsync();
    }

    private void ClearDisplayedLogs()
    {
        _logGeneration++;
        _eventLogService.Clear();
        NotifyLogStateChanged();
    }

    private void NotifyLogStateChanged()
    {
        OnPropertyChanged(nameof(LogSummary));
        OnPropertyChanged(nameof(LogOutput));
        OnPropertyChanged(nameof(LogLines));
    }

    private async Task ReloadPlatformLogsAsync(bool force = false)
    {
        var (generation, read) = await InvokeOnUiThreadFuncAsync(
                () => LoggingEnabled && !_clearingLogs && (force || IsLogWindowOpen)
                    ? (_logGeneration, ++_latestLogRead) : (-1, 0),
                DispatcherPriority.Background)
            .ConfigureAwait(false);
        if (generation < 0) return;

        try
        {
            var logs = await LoadRecentLogsOnWorkerAsync().ConfigureAwait(false);
            await InvokeOnUiThreadActionAsync(() =>
            {
                if (_clearingLogs || generation != _logGeneration) return;
                // Entries merge by id within this window, but only the newest read owns the error.
                if (read == _latestLogRead) LogLoadErrorMessage = string.Empty;
                ImportPlatformLogs(logs);
            }, DispatcherPriority.Background).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await InvokeOnUiThreadActionAsync(() =>
            {
                if (_clearingLogs || generation != _logGeneration || read != _latestLogRead) return;
                LogLoadErrorMessage = "Не удалось загрузить журнал. Повторите попытку, когда рабочий профиль доступен.";
            }, DispatcherPriority.Background).ConfigureAwait(false);
        }
    }

    private void ImportPlatformLogs(IEnumerable<AppLogEntry> logs)
    {
        if (_eventLogService.ImportPlatformLogs(logs)) NotifyLogStateChanged();
    }
}
