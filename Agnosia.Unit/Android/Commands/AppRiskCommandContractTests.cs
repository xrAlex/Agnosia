using Agnosia.Android.Api.Platform;
using Agnosia.Android.Commands.Handlers;
using Agnosia.Android.Commands;
using Agnosia.Models;
using Xunit;
using System.Text.Json;

namespace Agnosia.Unit.Android.Commands;

public sealed class AppRiskCommandContractTests
{
    [Fact]
    public void Only_rejected_background_starts_retry_for_one_replay_window()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), AppRiskCommandContract.BackgroundStartDelay("provider_busy", 0));
        Assert.Equal(TimeSpan.FromSeconds(16), AppRiskCommandContract.BackgroundStartDelay("provider_busy", 4));
        Assert.Null(AppRiskCommandContract.BackgroundStartDelay("provider_busy", 5));
        Assert.Null(AppRiskCommandContract.BackgroundStartDelay("grant_missing", 0));
        Assert.Null(AppRiskCommandContract.BackgroundStartDelay("provider_timeout", 0));
    }

    [Theory]
    [InlineData("provider_busy", true)]
    [InlineData("provider_timeout", true)]
    [InlineData("command_timeout", true)]
    [InlineData("operation_expired", false)]
    [InlineData("authentication_failed", false)]
    [InlineData(null, false)]
    public void Only_transient_poll_failures_are_retried(string? code, bool expected)
    {
        Assert.Equal(expected, AppRiskCommandContract.IsTransientPollFailure(code));
    }

    [Fact]
    public void Operation_requests_and_pending_response_have_distinct_wire_formats()
    {
        var id = Guid.NewGuid();
        var request = new AppRiskRequest("com.example", true, id, Poll: true);
        var json = JsonSerializer.Serialize(request, CommandJsonContext.Default.AppRiskRequest);
        Assert.Equal(request, JsonSerializer.Deserialize(json, CommandJsonContext.Default.AppRiskRequest));
        var result = JsonSerializer.Serialize(new AppServiceModel
        {
            PackageName = "com.example", Label = "Example"
        }, CommandJsonContext.Default.AppServiceModel);
        Assert.NotEqual(AppRiskCommandContract.PendingPayload, result);
    }

    [Fact]
    public async Task Slow_work_remains_pending_and_poll_does_not_start_another_job()
    {
        var store = new AppRiskOperationStore<string>(TimeProvider.System, TimeSpan.FromSeconds(20));
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = Guid.NewGuid();
        var result = store.Start(id, "com.example", _ => completion.Task);
        Assert.NotNull(result);
        Assert.False(result.IsCompleted);
        Assert.Same(result, store.Poll(id, "com.example"));
        completion.SetResult("done");
        Assert.Equal("done", await result.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        store.CancelPending();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("com.example", true)]
    [InlineData("com.Example_2", true)]
    [InlineData("com..example", false)]
    [InlineData("com.example.", false)]
    [InlineData("com.2example", false)]
    [InlineData("../com.example", false)]
    [InlineData("com.example/other", false)]
    [InlineData("com.example\n", false)]
    public void Package_name_is_validated_before_access(string? name, bool expected)
    {
        Assert.Equal(expected, AppRiskCommandContract.IsValidPackageName(name));
    }

    [Fact]
    public void Response_only_updates_the_matching_user_application()
    {
        var app = new AppSnapshot("com.example", "Example", "/data/app/base.apk", [],
            ProfileKind.Work, false, false, true, true, true, IsInternetBlocked: true);
        var report = new AppPrivacyReport { CodeState = ApkCheckState.Partial, VpnTargetCount = 3 };
        var result = new AppServiceModel
        {
            PackageName = "com.example",
            Label = "Other label",
            SourceDirectory = "/unrelated",
            PermissionRiskScore = 7,
            PrivacyReport = report
        };
        var updated = AppRiskCommandContract.Apply(app, result);
        Assert.NotNull(updated);
        Assert.Equal(7, updated.PermissionRiskScore);
        Assert.Same(report, updated.PrivacyReport);
        Assert.Equal(app.Label, updated.Label);
        Assert.Equal(app.SourceDirectory, updated.SourceDirectory);
        Assert.True(updated.IsInternetBlocked);
        Assert.Null(AppRiskCommandContract.Apply(app, null));
        Assert.Null(AppRiskCommandContract.Apply(app with { IsSystem = true }, result));
        Assert.Null(AppRiskCommandContract.Apply(app, new AppServiceModel
        {
            PackageName = "com.other", Label = "Other"
        }));
        Assert.Null(AppRiskCommandContract.Apply(app, new AppServiceModel
        {
            PackageName = "com.example", Label = "System", IsSystem = true
        }));
    }

    [Fact]
    public void Transport_omits_apk_paths_and_icons()
    {
        var result = AppRiskCommandContract.WithoutUnrelatedData(new AppServiceModel
        {
            PackageName = "com.example",
            Label = "Example",
            SourceDirectory = "/data/app/base.apk",
            SplitApks = ["/data/app/split.apk"],
            IconPng = [1, 2, 3],
            PrivacyReport = new AppPrivacyReport { CodeState = ApkCheckState.Checked }
        });
        Assert.Null(result.SourceDirectory);
        Assert.Empty(result.SplitApks);
        Assert.Null(result.IconPng);
        Assert.Equal(ApkCheckState.Checked, result.PrivacyReport?.CodeState);
    }

    [Fact]
    public async Task Completed_work_can_be_polled_only_by_matching_operation_and_package()
    {
        var store = new AppRiskOperationStore<string>(TimeProvider.System, TimeSpan.FromSeconds(20));
        var id = Guid.NewGuid();
        var result = store.Start(id, "com.example", _ => Task.FromResult<string?>("done"));
        Assert.NotNull(result);
        Assert.Equal("done", await result);
        Assert.Same(result, store.Poll(id, "com.example"));
        Assert.Null(store.Poll(id, "com.other"));
        Assert.Null(store.Poll(Guid.NewGuid(), "com.example"));
        Assert.Null(store.Start(Guid.Empty, "com.example", _ => Task.FromResult<string?>("invalid")));
        store.CancelPending();
        Assert.Null(store.Poll(id, "com.example"));
    }

    [Fact]
    public async Task New_work_cancels_old_work_and_stale_polls_do_not_restart_it()
    {
        var store = new AppRiskOperationStore<string>(TimeProvider.System, TimeSpan.FromSeconds(20));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldId = Guid.NewGuid();
        var old = store.Start(oldId, "com.old", async token =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return "old";
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        var nextId = Guid.NewGuid();
        var next = store.Start(nextId, "com.next", _ => Task.FromResult<string?>("new"));
        Assert.NotNull(old);
        Assert.NotNull(next);
        Assert.Null(await old.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        Assert.Equal("new", await next.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        Assert.Null(store.Poll(oldId, "com.old"));
        store.Cancel(oldId, "com.old");
        Assert.Same(next, store.Poll(nextId, "com.next"));
        store.CancelPending();
    }

    [Fact]
    public async Task Cancellation_releases_the_only_work_slot()
    {
        var store = new AppRiskOperationStore<string>(TimeProvider.System, TimeSpan.FromSeconds(20));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = Guid.NewGuid();
        var work = store.Start(id, "com.example", async token =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return "unreachable";
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        store.Cancel(id, "com.example");
        Assert.NotNull(work);
        Assert.Null(await work.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        var next = store.Start(Guid.NewGuid(), "com.next", _ => Task.FromResult<string?>("next"));
        Assert.NotNull(next);
        Assert.Equal("next", await next.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        store.CancelPending();
    }
}
