using Agnosia.Models;
using Agnosia.Platform;
using Agnosia.Services;
using Avalonia.Threading;

namespace Agnosia.ViewModels;

internal enum SettingsSaveStatus
{
    Starting,
    Succeeded,
    SynchronizationPending,
    Failed
}

internal sealed class DashboardSettingsSaveCoordinator
{
    private readonly ISettingsPlatformService _settingsService;
    private readonly DebouncedAsyncAction _saveDebouncer;
    private readonly Func<bool> _canQueue;
    private readonly Func<bool> _canProcess;
    private readonly Func<DashboardSection> _getSelectedSection;
    private readonly Func<AppSettingsSnapshot> _captureSettings;
    private readonly Func<Task> _refreshAsync;
    private readonly Action<SettingsSaveStatus, string?> _setStatus;
    private readonly Func<Exception, string, string> _resolveExceptionMessage;
    private bool _isProcessing;
    private bool _hasPendingSave;
    private bool _hasPendingCatalogReload;
    private bool _loadedShowAllApps;
    private int _saveVersion;
    private readonly Dictionary<string, int> _lastEdits = new(StringComparer.Ordinal);
    private (int Version, bool ShowAllApps) _lastSavedFilter;

    public int CompletedVersion { get; private set; }

    public bool CanApply(string property, int versionAtRead) => _lastEdits.GetValueOrDefault(property) <= versionAtRead;

    // An in-flight save can finish between reading the profile and starting its inventory load.
    public bool ResolveCatalogFilter(bool loaded, int versionAtRead) =>
        _lastSavedFilter.Version > versionAtRead ? _lastSavedFilter.ShowAllApps : loaded;

    public DashboardSettingsSaveCoordinator(
        ISettingsPlatformService settingsService,
        TimeSpan saveDelay,
        Func<bool> canQueue,
        Func<bool> canProcess,
        Func<DashboardSection> getSelectedSection,
        Func<AppSettingsSnapshot> captureSettings,
        Func<Task> refreshAsync,
        Action<SettingsSaveStatus, string?> setStatus,
        Func<Exception, string, string> resolveExceptionMessage,
        Func<Exception, string, Task> reportErrorOnUiThreadAsync,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _canQueue = canQueue ?? throw new ArgumentNullException(nameof(canQueue));
        _canProcess = canProcess ?? throw new ArgumentNullException(nameof(canProcess));
        _getSelectedSection = getSelectedSection ?? throw new ArgumentNullException(nameof(getSelectedSection));
        _captureSettings = captureSettings ?? throw new ArgumentNullException(nameof(captureSettings));
        _refreshAsync = refreshAsync ?? throw new ArgumentNullException(nameof(refreshAsync));
        _setStatus = setStatus ?? throw new ArgumentNullException(nameof(setStatus));
        _resolveExceptionMessage = resolveExceptionMessage ?? throw new ArgumentNullException(nameof(resolveExceptionMessage));
        _saveDebouncer = new DebouncedAsyncAction(
            saveDelay,
            exception => reportErrorOnUiThreadAsync(exception, "SettingsScheduleFailed"),
            delayAsync ?? Task.Delay);
    }

    public void SetLoadedShowAllApps(bool showAllApps)
    {
        _loadedShowAllApps = showAllApps;
        _hasPendingCatalogReload = false;
    }

    public void Queue(string property)
    {
        if (!_canQueue()) return;

        _lastEdits[property] = ++_saveVersion;
        _hasPendingSave = true;
        Schedule();
    }

    private void CancelPending() => _saveDebouncer.Cancel();

    public void TryStartQueued()
    {
        if (_isProcessing || !_canProcess() || !_hasPendingSave) return;

        CancelPending();
        _ = ProcessQueuedSavesAsync();
    }

    public void TryStartPendingCatalogRefresh()
    {
        if (!_hasPendingCatalogReload
            || _hasPendingSave
            || _getSelectedSection() is not (DashboardSection.Apps or DashboardSection.Overview)
            || _isProcessing
            || !_canProcess())
            return;

        _hasPendingCatalogReload = false;
        _ = _refreshAsync();
    }

    private void Schedule()
    {
        CancelPending();
        _saveDebouncer.Schedule(TryStartQueuedAfterDelayAsync);
    }

    private async Task TryStartQueuedAfterDelayAsync(CancellationToken cancellationToken)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!cancellationToken.IsCancellationRequested) TryStartQueued();
        }, DispatcherPriority.Background);
    }

    private async Task ProcessQueuedSavesAsync()
    {
        if (_isProcessing) return;

        _isProcessing = true;

        try
        {
            while (_hasPendingSave && _canProcess())
            {
                _hasPendingSave = false;
                var saveVersion = _saveVersion;
                var settings = _captureSettings();
                _setStatus(SettingsSaveStatus.Starting, null);

                try
                {
                    var (savedLocally, result) = await _settingsService.SaveDashboardSettingsAsync(settings);
                    var status = result.Succeeded
                        ? SettingsSaveStatus.Succeeded
                        : savedLocally ? SettingsSaveStatus.SynchronizationPending : SettingsSaveStatus.Failed;
                    _setStatus(
                        status,
                        result.Succeeded
                            ? null
                            : string.IsNullOrWhiteSpace(result.Message)
                                ? "SettingsApplyFailed"
                                : result.Message);

                    if (savedLocally)
                    {
                        _lastSavedFilter = (saveVersion, settings.ShowAllApps);
                        _hasPendingCatalogReload = settings.ShowAllApps != _loadedShowAllApps;
                    }
                }
                catch (Exception exception)
                {
                    _setStatus(SettingsSaveStatus.Failed, _resolveExceptionMessage(exception, "SettingsSaveFailed"));
                }
                finally
                {
                    CompletedVersion = saveVersion;
                }
            }
        }
        catch (Exception exception)
        {
            _setStatus(SettingsSaveStatus.Failed, _resolveExceptionMessage(exception, "SettingsQueueFailed"));
        }
        finally
        {
            _isProcessing = false;
            if (_hasPendingSave)
                TryStartQueued();
            else
                TryStartPendingCatalogRefresh();
        }
    }
}
