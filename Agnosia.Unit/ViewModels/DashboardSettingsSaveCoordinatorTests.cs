using Agnosia.Models;
using Agnosia.Unit.TestDoubles;
using Agnosia.Unit.TestSupport;
using Agnosia.ViewModels;
using Xunit;

namespace Agnosia.Unit.ViewModels;

public sealed class DashboardSettingsSaveCoordinatorTests
{
    // Проверяет, что сохранение не ставится в очередь, когда queue запрещен.
    [Fact]
    public void Queue_ignores_request_when_queueing_is_disabled()
    {
        var services = new TestPlatformServices();
        var coordinator = CreateCoordinator(
            services,
            canQueue: () => false);

        coordinator.Queue(nameof(AppSettingsSnapshot.LoggingEnabled));
        coordinator.TryStartQueued();

        Assert.Empty(services.SavedSettings);
    }

    // Проверяет сохранение текущих настроек и сброс статуса ошибки.
    [Fact]
    public async Task TryStartQueued_saves_captured_settings_and_clears_status()
    {
        var services = new TestPlatformServices();
        var statuses = new List<(bool IsError, string? Message)>();
        var settings = AppSettingsSnapshot.Default with
        {
            LoggingEnabled = false,
            CommandTransport = CommandTransportPreference.Provider
        };
        var coordinator = CreateCoordinator(
            services,
            captureSettings: () => settings,
            setStatus: statuses.Add);

        coordinator.Queue(nameof(AppSettingsSnapshot.LoggingEnabled));
        coordinator.TryStartQueued();

        await AsyncAssert.EventuallyAsync(
            () => services.SavedSettings.Count == 1,
            "Queued settings should be saved once.");

        Assert.Equal(settings, services.SavedSettings[0]);
        Assert.Contains((false, null), statuses);
    }

    [Theory]
    [InlineData(DashboardSection.Apps)]
    [InlineData(DashboardSection.Overview)]
    public async Task Successful_save_refreshes_catalog_when_visible(DashboardSection section)
    {
        var services = new TestPlatformServices();
        var refreshCount = 0;
        var coordinator = CreateCoordinator(
            services,
            getSelectedSection: () => section,
            captureSettings: () => AppSettingsSnapshot.Default with { ShowAllApps = true },
            refreshAsync: () =>
            {
                refreshCount++;
                return Task.CompletedTask;
            });
        coordinator.SetLoadedShowAllApps(false);

        coordinator.Queue(nameof(AppSettingsSnapshot.ShowAllApps));
        coordinator.TryStartQueued();

        await AsyncAssert.EventuallyAsync(
            () => refreshCount == 1,
            "A visible catalog or summary should refresh when the filter is saved.");
    }

    [Theory]
    [InlineData(DashboardSection.Apps)]
    [InlineData(DashboardSection.Overview)]
    public async Task Successful_save_defers_reload_until_the_catalog_or_summary_is_visible(DashboardSection destination)
    {
        var services = new TestPlatformServices();
        var selectedSection = DashboardSection.Settings;
        var refreshCount = 0;
        var coordinator = CreateCoordinator(
            services,
            getSelectedSection: () => selectedSection,
            captureSettings: () => AppSettingsSnapshot.Default with { ShowAllApps = true },
            refreshAsync: () =>
            {
                refreshCount++;
                return Task.CompletedTask;
            });
        coordinator.SetLoadedShowAllApps(false);

        coordinator.Queue(nameof(AppSettingsSnapshot.ShowAllApps));
        coordinator.TryStartQueued();

        await AsyncAssert.EventuallyAsync(
            () => services.SavedSettings.Count == 1,
            "Queued settings should be saved before catalog refresh is considered.");
        Assert.Equal(0, refreshCount);

        selectedSection = DashboardSection.Modules;
        coordinator.TryStartPendingCatalogRefresh();
        Assert.Equal(0, refreshCount);
        selectedSection = destination;
        coordinator.TryStartPendingCatalogRefresh();

        Assert.Equal(1, refreshCount);
    }

    [Fact]
    public void Deferred_refresh_runs_when_the_overview_becomes_idle()
    {
        var services = new TestPlatformServices();
        var section = DashboardSection.Settings;
        var busy = false;
        var refreshCount = 0;
        var coordinator = CreateCoordinator(
            services,
            canProcess: () => !busy,
            getSelectedSection: () => section,
            captureSettings: () => AppSettingsSnapshot.Default with { ShowAllApps = true },
            refreshAsync: () =>
            {
                refreshCount++;
                return Task.CompletedTask;
            });
        coordinator.Queue(nameof(AppSettingsSnapshot.ShowAllApps));
        coordinator.TryStartQueued();

        busy = true;
        section = DashboardSection.Overview;
        coordinator.TryStartPendingCatalogRefresh();
        Assert.Equal(0, refreshCount);
        busy = false;
        coordinator.TryStartPendingCatalogRefresh();
        Assert.Equal(1, refreshCount);
    }

    [Fact]
    public void Pending_work_sync_does_not_block_a_locally_saved_catalog_filter()
    {
        var services = new TestPlatformServices { SettingsSyncResult = OperationResult.Failure("Sync pending") };
        var statuses = new List<(bool IsError, string? Message)>();
        var refreshCount = 0;
        var section = DashboardSection.Settings;
        var coordinator = CreateCoordinator(services,
            getSelectedSection: () => section,
            captureSettings: () => AppSettingsSnapshot.Default with { ShowAllApps = true },
            refreshAsync: () =>
            {
                refreshCount++;
                return Task.CompletedTask;
            },
            setStatus: statuses.Add);
        coordinator.SetLoadedShowAllApps(false);
        var startedReadingAt = coordinator.CompletedVersion;
        coordinator.Queue(nameof(AppSettingsSnapshot.ShowAllApps));
        coordinator.TryStartQueued();

        Assert.Equal((true, "Sync pending"), statuses[^1]);
        Assert.Equal(0, refreshCount);
        Assert.True(coordinator.ResolveCatalogFilter(false, startedReadingAt));
        section = DashboardSection.Apps;
        coordinator.TryStartPendingCatalogRefresh();
        coordinator.TryStartPendingCatalogRefresh();
        Assert.Equal(1, refreshCount);
    }

    [Fact]
    public async Task A_newer_rejected_save_does_not_discard_an_already_saved_filter_change()
    {
        var first = new TaskCompletionSource<OperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices
        {
            SaveSettingsHandler = (value, _) => value.LoggingEnabled
                ? first.Task : Task.FromResult(OperationResult.Failure("Rejected"))
        };
        var refreshes = 0;
        var settings = AppSettingsSnapshot.Default with { ShowAllApps = true };
        var coordinator = CreateCoordinator(services,
            getSelectedSection: () => DashboardSection.Overview,
            captureSettings: () => settings,
            refreshAsync: () =>
            {
                Interlocked.Increment(ref refreshes);
                return Task.CompletedTask;
            });
        coordinator.Queue(nameof(AppSettingsSnapshot.ShowAllApps));
        coordinator.TryStartQueued();
        settings = settings with { LoggingEnabled = false };
        coordinator.Queue(nameof(AppSettingsSnapshot.LoggingEnabled));
        first.SetResult(OperationResult.Success("Ok"));

        await AsyncAssert.EventuallyAsync(() => Volatile.Read(ref refreshes) == 1,
            "The first persisted filter change should refresh the catalog.");
        Assert.Equal(2, services.SavedSettings.Count);
        coordinator.TryStartPendingCatalogRefresh();
        Assert.Equal(1, refreshes);
    }

    [Fact]
    public async Task A_save_finishing_during_a_read_supersedes_only_older_snapshots()
    {
        var completion = new TaskCompletionSource<OperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices { SaveSettingsHandler = (_, _) => completion.Task };
        var coordinator = CreateCoordinator(services,
            captureSettings: () => AppSettingsSnapshot.Default with { ShowAllApps = true });
        var filter = nameof(AppSettingsSnapshot.ShowAllApps);
        coordinator.Queue(filter);
        coordinator.TryStartQueued();
        var startedReadingAt = coordinator.CompletedVersion;
        Assert.False(coordinator.CanApply(filter, startedReadingAt));
        Assert.True(coordinator.CanApply(nameof(AppSettingsSnapshot.LoggingEnabled), startedReadingAt));

        completion.SetResult(OperationResult.Success("Ok"));
        await AsyncAssert.EventuallyAsync(() => coordinator.CompletedVersion > startedReadingAt,
            "The settings save did not complete.");

        Assert.False(coordinator.CanApply(filter, startedReadingAt));
        Assert.True(coordinator.ResolveCatalogFilter(false, startedReadingAt));
        Assert.True(coordinator.CanApply(filter, coordinator.CompletedVersion));
        Assert.False(coordinator.ResolveCatalogFilter(false, coordinator.CompletedVersion));
    }

    [Fact]
    public void Opening_overview_waits_for_the_latest_filter_edit_before_reloading()
    {
        var services = new TestPlatformServices();
        var section = DashboardSection.Settings;
        var settings = AppSettingsSnapshot.Default with { ShowAllApps = true };
        var refreshCount = 0;
        var coordinator = CreateCoordinator(
            services,
            getSelectedSection: () => section,
            captureSettings: () => settings,
            refreshAsync: () =>
            {
                refreshCount++;
                return Task.CompletedTask;
            });
        coordinator.SetLoadedShowAllApps(false);
        coordinator.Queue(nameof(AppSettingsSnapshot.ShowAllApps));
        coordinator.TryStartQueued();

        settings = settings with { ShowAllApps = false };
        coordinator.Queue(nameof(AppSettingsSnapshot.ShowAllApps));
        section = DashboardSection.Overview;
        coordinator.TryStartPendingCatalogRefresh();
        Assert.Equal(0, refreshCount);
        coordinator.TryStartQueued();

        Assert.Equal(2, services.SavedSettings.Count);
        Assert.False(services.SavedSettings.Last().ShowAllApps);
        Assert.Equal(0, refreshCount);
    }

    // Проверяет ошибочный результат сохранения и отсутствие refresh каталога.
    [Fact]
    public async Task Failed_save_sets_error_status_and_skips_catalog_refresh()
    {
        var services = new TestPlatformServices
        {
            DefaultOperationResult = OperationResult.Failure("Settings rejected")
        };
        var statuses = new List<(bool IsError, string? Message)>();
        var refreshCount = 0;
        var coordinator = CreateCoordinator(
            services,
            getSelectedSection: () => DashboardSection.Apps,
            captureSettings: () => AppSettingsSnapshot.Default with { ShowAllApps = true },
            refreshAsync: () =>
            {
                refreshCount++;
                return Task.CompletedTask;
            },
            setStatus: statuses.Add);
        coordinator.SetLoadedShowAllApps(false);

        coordinator.Queue(nameof(AppSettingsSnapshot.ShowAllApps));
        coordinator.TryStartQueued();

        await AsyncAssert.EventuallyAsync(
            () => statuses.Contains((true, "Settings rejected")),
            "Failed save should publish the platform error.");

        Assert.Equal(0, refreshCount);
    }

    // Проверяет преобразование исключения сохранения через resolver fallback-сообщения.
    [Fact]
    public async Task Save_exception_uses_resolver_fallback_message()
    {
        var services = new TestPlatformServices
        {
            SaveSettingsHandler = (_, _) => throw new InvalidOperationException("storage unavailable")
        };
        var statuses = new List<(bool IsError, string? Message)>();
        var coordinator = CreateCoordinator(
            services,
            setStatus: statuses.Add,
            resolveExceptionMessage: (exception, fallback) => $"{fallback}:{exception.GetType().Name}");

        coordinator.Queue(nameof(AppSettingsSnapshot.LoggingEnabled));
        coordinator.TryStartQueued();

        await AsyncAssert.EventuallyAsync(
            () => statuses.Contains((true, "SettingsSaveFailed:InvalidOperationException")),
            "Save exceptions should be translated through the provided resolver.");
    }

    // Проверяет coalescing: несколько Queue до обработки сохраняют только последний snapshot.
    [Fact]
    public async Task Multiple_queued_saves_before_processing_save_latest_snapshot()
    {
        var services = new TestPlatformServices();
        var settings = AppSettingsSnapshot.Default;
        var coordinator = CreateCoordinator(
            services,
            captureSettings: () => settings);

        settings = AppSettingsSnapshot.Default with { LoggingEnabled = false };
        coordinator.Queue(nameof(AppSettingsSnapshot.LoggingEnabled));
        settings = AppSettingsSnapshot.Default with { DisableVpnBeforeWorkLaunch = true };
        coordinator.Queue(nameof(AppSettingsSnapshot.DisableVpnBeforeWorkLaunch));
        settings = AppSettingsSnapshot.Default with { EnableVpnAfterWorkFreeze = true };
        coordinator.Queue(nameof(AppSettingsSnapshot.EnableVpnAfterWorkFreeze));
        coordinator.TryStartQueued();

        await AsyncAssert.EventuallyAsync(
            () => services.SavedSettings.Count == 1,
            "Coalesced settings queue should save once.");

        Assert.Equal(settings, services.SavedSettings[0]);
    }

    // Проверяет, что Queue во время активного сохранения запускает второй проход.
    [Fact]
    public async Task Queue_during_processing_runs_second_save_pass()
    {
        var services = new TestPlatformServices();
        var firstSaveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        services.SaveSettingsHandler = async (_, cancellationToken) =>
        {
            firstSaveStarted.TrySetResult();
            await releaseSave.Task.WaitAsync(cancellationToken);
            return OperationResult.Success("Ok");
        };
        var settings = AppSettingsSnapshot.Default with { LoggingEnabled = false };
        var coordinator = CreateCoordinator(
            services,
            captureSettings: () => settings);

        coordinator.Queue(nameof(AppSettingsSnapshot.LoggingEnabled));
        coordinator.TryStartQueued();
        await firstSaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        settings = AppSettingsSnapshot.Default with { DisableVpnBeforeWorkLaunch = true };
        coordinator.Queue(nameof(AppSettingsSnapshot.DisableVpnBeforeWorkLaunch));
        releaseSave.SetResult();

        await AsyncAssert.EventuallyAsync(
            () => services.SavedSettings.Count == 2,
            "Queueing during processing should produce a second save pass.");

        Assert.Equal(
            AppSettingsSnapshot.Default with { LoggingEnabled = false },
            services.SavedSettings[0]);
        Assert.Equal(settings, services.SavedSettings[1]);
    }

    // Проверяет, что processing guard удерживает save до явного TryStartQueued после разблокировки.
    [Fact]
    public async Task Queued_save_waits_until_can_process_becomes_true()
    {
        var services = new TestPlatformServices();
        var canProcess = false;
        var coordinator = CreateCoordinator(
            services,
            canProcess: () => canProcess);

        coordinator.Queue(nameof(AppSettingsSnapshot.LoggingEnabled));
        coordinator.TryStartQueued();

        Assert.Empty(services.SavedSettings);

        canProcess = true;
        coordinator.TryStartQueued();

        await AsyncAssert.EventuallyAsync(
            () => services.SavedSettings.Count == 1,
            "Queued save should start after processing becomes available.");
    }

    private static DashboardSettingsSaveCoordinator CreateCoordinator(
        TestPlatformServices settingsService,
        Func<bool>? canQueue = null,
        Func<bool>? canProcess = null,
        Func<DashboardSection>? getSelectedSection = null,
        Func<AppSettingsSnapshot>? captureSettings = null,
        Func<Task>? refreshAsync = null,
        Action<(bool IsError, string? Message)>? setStatus = null,
        Func<Exception, string, string>? resolveExceptionMessage = null)
    {
        return new DashboardSettingsSaveCoordinator(
            settingsService,
            TimeSpan.FromDays(1),
            canQueue ?? (() => true),
            canProcess ?? (() => true),
            getSelectedSection ?? (() => DashboardSection.Settings),
            captureSettings ?? (() => AppSettingsSnapshot.Default),
            refreshAsync ?? (() => Task.CompletedTask),
            (status, message) => setStatus?.Invoke((
                status is SettingsSaveStatus.Failed or SettingsSaveStatus.SynchronizationPending, message)),
            resolveExceptionMessage ?? ((_, fallback) => fallback),
            (_, _) => Task.CompletedTask);
    }
}
