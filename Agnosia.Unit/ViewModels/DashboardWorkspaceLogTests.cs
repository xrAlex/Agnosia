using Agnosia.Models;
using Agnosia.Unit.TestDoubles;
using Agnosia.Unit.TestSupport;
using Agnosia.ViewModels;
using CommunityToolkit.Mvvm.Input;
using Xunit;

namespace Agnosia.Unit.ViewModels;

public sealed class DashboardWorkspaceLogTests
{
    [Fact]
    public async Task Copy_feedback_shows_the_latest_result_and_clears_on_reopen()
    {
        var owner = TestWorkspaceFactory.Create(new TestPlatformServices { RecentLogs = [OldEntry()] });
        owner.LoggingEnabled = true;
        await owner.OpenLogsCommand.ExecuteAsync(null);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCopy = owner.CopyLogsAsync(_ => pending.Task);
        await owner.CopyLogsAsync(_ => throw new IOException("private path"));

        Assert.True(owner.IsLogCopyError);
        Assert.True(owner.HasLogCopyMessage);
        Assert.DoesNotContain("private path", owner.LogCopyMessage);
        pending.SetResult();
        await firstCopy;
        Assert.True(owner.IsLogCopyError);

        string? copied = null;
        await owner.CopyLogsAsync(text => { copied = text; return Task.CompletedTask; });
        Assert.Equal(owner.LogOutputWithDeviceInfo, copied);
        Assert.False(owner.IsLogCopyError);
        Assert.True(owner.HasLogCopyMessage);

        owner.CloseLogsCommand.Execute(null);
        await owner.OpenLogsCommand.ExecuteAsync(null);
        Assert.False(owner.HasLogCopyMessage);
    }

    [Fact]
    public async Task Copy_completion_after_clear_or_reopen_does_not_show_stale_feedback()
    {
        var owner = TestWorkspaceFactory.Create(new TestPlatformServices());
        owner.LoggingEnabled = true;
        await owner.OpenLogsCommand.ExecuteAsync(null);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var copying = owner.CopyLogsAsync(_ => pending.Task);
        await ClearAsync(owner);
        pending.SetException(new IOException());
        await copying;
        Assert.False(owner.HasLogCopyMessage);

        var afterClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        copying = owner.CopyLogsAsync(_ => afterClose.Task);
        owner.CloseLogsCommand.Execute(null);
        await owner.OpenLogsCommand.ExecuteAsync(null);
        afterClose.SetResult();
        await copying;
        Assert.False(owner.HasLogCopyMessage);

        await owner.CopyLogsAsync(null);
        Assert.True(owner.IsLogCopyError);
        Assert.True(owner.HasLogCopyMessage);
    }

    [Fact]
    public async Task Closing_logs_during_read_does_not_reopen_the_window()
    {
        var read = new TaskCompletionSource<IReadOnlyList<AppLogEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices
        {
            LoadLogsHandler = () => { started.SetResult(); return read.Task; }
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        viewModel.LoggingEnabled = true;

        var opening = viewModel.OpenLogsCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var wasOpenWhileLoading = viewModel.IsLogWindowOpen;
        viewModel.CloseLogsCommand.Execute(null);
        read.SetResult([OldEntry()]);
        await opening;

        Assert.True(wasOpenWhileLoading);
        Assert.False(viewModel.IsLogWindowOpen);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_the_latest_log_read_updates_the_error_while_entries_still_merge(bool latestSucceeded)
    {
        var read = new TaskCompletionSource<IReadOnlyList<AppLogEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            LoadLogsHandler = () => { started.SetResult(); return read.Task; }
        };
        var owner = TestWorkspaceFactory.Create(services);
        await owner.EnsureInitializedAsync();
        var opening = owner.OpenLogsCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        services.LoadLogsHandler = latestSucceeded ? null : () => throw new IOException();
        services.RecentLogs = [OldEntry()];
        await owner.RefreshCommand.ExecuteAsync(null);
        if (latestSucceeded) read.SetException(new IOException());
        else read.SetResult([OldEntry()]);
        await opening;

        Assert.Equal(!latestSucceeded, owner.HasLogLoadError);
        Assert.Contains("old-event", owner.LogOutput);
    }

    [Fact]
    public async Task Failed_log_read_preserves_entries_and_releases_dashboard_refresh()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(settings: AppSettingsSnapshot.Default with { LoggingEnabled = true }),
            RecentLogs = [OldEntry()]
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        await viewModel.OpenLogsCommand.ExecuteAsync(null);
        services.LoadLogsHandler = () => throw new InvalidOperationException("unavailable archive");

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsDashboardRefreshing);
        Assert.False(viewModel.IsOperationActive);
        Assert.False(viewModel.StatusIsError);
        Assert.True(viewModel.HasLogLoadError);
        Assert.Contains("old-event", viewModel.LogOutput);

        services.LoadLogsHandler = null;
        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.False(viewModel.IsDashboardRefreshing);
        Assert.False(viewModel.StatusIsError);
        Assert.False(viewModel.HasLogLoadError);
    }

    [Fact]
    public async Task A_log_read_failure_does_not_prevent_refresh_on_resume()
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(settings: AppSettingsSnapshot.Default with { LoggingEnabled = true }),
            LoadLogsHandler = () => throw new InvalidOperationException("temporarily unavailable")
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await viewModel.EnsureInitializedAsync();
        await viewModel.OpenLogsCommand.ExecuteAsync(null);
        var previousLoads = services.DashboardProfileLoadCount;
        services.LoadLogsHandler = null;

        viewModel.HandlePrimaryActivityResumed();

        await AsyncAssert.EventuallyAsync(() => services.DashboardProfileLoadCount > previousLoads,
            "A transient log failure must not disable dashboard refresh on resume.");
    }

    [Fact]
    public async Task Clearing_logs_removes_archives_before_reopening()
    {
        var services = new TestPlatformServices { RecentLogs = [OldEntry()] };
        var viewModel = TestWorkspaceFactory.Create(services);
        viewModel.LoggingEnabled = true;
        await viewModel.OpenLogsCommand.ExecuteAsync(null);
        Assert.Contains("old-event", viewModel.LogOutput);

        await ClearAsync(viewModel);
        await viewModel.OpenLogsCommand.ExecuteAsync(null);

        Assert.Empty(services.RecentLogs);
        Assert.DoesNotContain("old-event", viewModel.LogOutput);
    }

    [Fact]
    public async Task Read_started_before_clear_cannot_restore_deleted_entries()
    {
        var read = new TaskCompletionSource<IReadOnlyList<AppLogEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices
        {
            LoadLogsHandler = () => { started.SetResult(); return read.Task; }
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        viewModel.LoggingEnabled = true;
        var opening = viewModel.OpenLogsCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await ClearAsync(viewModel);
        read.SetResult([OldEntry()]);
        await opening;

        Assert.DoesNotContain("old-event", viewModel.LogOutput);
    }

    [Fact]
    public async Task A_partial_clear_warns_in_the_open_log_and_preserves_access_to_remaining_entries()
    {
        var services = new TestPlatformServices
        {
            RecentLogs = [OldEntry()],
            ClearLogsHandler = () => Task.FromResult(OperationResult.Failure("work archive unavailable"))
        };
        var owner = TestWorkspaceFactory.Create(services);
        owner.LoggingEnabled = true;
        await owner.OpenLogsCommand.ExecuteAsync(null);
        await ClearAsync(owner);

        Assert.Equal("work archive unavailable", owner.LogClearErrorMessage);
        Assert.Contains("old-event", owner.LogOutput);
        Assert.False(owner.HasLogLoadError);
        Assert.False(owner.StatusIsError);

        services.ClearLogsHandler = null;
        await ClearAsync(owner);
        Assert.False(owner.HasLogClearError);
        Assert.DoesNotContain("old-event", owner.LogOutput);
    }

    [Fact]
    public async Task Failed_clear_does_not_report_success_or_expose_exception_details()
    {
        var services = new TestPlatformServices { ClearLogsHandler = () => throw new IOException("private path") };
        var owner = TestWorkspaceFactory.Create(services);
        owner.LoggingEnabled = true;
        await owner.OpenLogsCommand.ExecuteAsync(null);
        await ClearAsync(owner);

        Assert.True(owner.HasLogClearError);
        Assert.DoesNotContain("private path", owner.LogClearErrorMessage);
        owner.CloseLogsCommand.Execute(null);
        Assert.False(owner.HasLogClearError);
    }

    [Fact]
    public async Task Reopening_during_clear_loads_the_remaining_logs_without_the_old_dialog_error()
    {
        var clear = new TaskCompletionSource<OperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TestPlatformServices
        {
            RecentLogs = [OldEntry()],
            ClearLogsHandler = () => clear.Task
        };
        var owner = TestWorkspaceFactory.Create(services);
        owner.LoggingEnabled = true;
        await owner.OpenLogsCommand.ExecuteAsync(null);
        var clearing = ClearAsync(owner);
        owner.CloseLogsCommand.Execute(null);
        await owner.OpenLogsCommand.ExecuteAsync(null);
        clear.SetResult(OperationResult.Failure("Old failure"));
        await clearing;

        Assert.Contains("old-event", owner.LogOutput);
        Assert.False(owner.HasLogClearError);
        Assert.NotEqual("Old failure", owner.StatusMessage);
    }

    [Fact]
    public async Task Failed_archive_clear_is_reported()
    {
        var services = new TestPlatformServices
        {
            ClearLogsHandler = () => Task.FromResult(OperationResult.Failure("work archive unavailable"))
        };
        var viewModel = TestWorkspaceFactory.Create(services);
        await ClearAsync(viewModel);
        Assert.Contains("work archive unavailable", viewModel.StatusMessage);
    }

    private static AppLogEntry OldEntry() => new("old", DateTimeOffset.Now,
        ProfileKind.Work, AppLogLevel.Information, "test", "old-event");

    private static Task ClearAsync(DashboardWorkspaceViewModel viewModel)
    {
        if (viewModel.ClearLogsCommand is IAsyncRelayCommand asyncCommand)
            return asyncCommand.ExecuteAsync(null);
        viewModel.ClearLogsCommand.Execute(null);
        return Task.CompletedTask;
    }
}
