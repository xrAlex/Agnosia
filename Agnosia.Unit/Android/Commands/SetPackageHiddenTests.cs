using Agnosia.Android.Commands.Handlers;
using Xunit;

namespace Agnosia.Unit.Android.Commands;

public sealed class SetPackageHiddenTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A_missing_package_is_not_a_successful_manual_change(bool hidden, bool afterInstall)
    {
        var handler = new SetPackageHiddenCommandHandler(hidden);
        var result = await handler.ApplyAsync(afterInstall, () => PackageVisibilityResult.Missing,
            _ => throw new InvalidOperationException("Unexpected retry"), TestContext.Current.CancellationToken);
        Assert.Equal(PackageVisibilityResult.Missing, result);
    }

    [Fact]
    public async Task An_unavailable_package_manager_does_not_imply_the_package_is_missing()
    {
        var handler = new SetPackageHiddenCommandHandler(true);
        var result = await handler.ApplyAsync(false, () => PackageVisibilityResult.Unavailable,
            _ => throw new InvalidOperationException("Unexpected retry"), TestContext.Current.CancellationToken);
        Assert.Equal(PackageVisibilityResult.Unavailable, result);
    }

    [Fact]
    public async Task Copy_tries_immediately_and_stops_at_first_confirmation()
    {
        var handler = new SetPackageHiddenCommandHandler(true);
        var attempts = new Queue<PackageVisibilityResult>(
            [PackageVisibilityResult.Missing, PackageVisibilityResult.Rejected, PackageVisibilityResult.Applied]);
        var waits = 0;
        var result = await handler.ApplyAsync(true, attempts.Dequeue, _ =>
        {
            Assert.Equal(2 - waits, attempts.Count);
            waits++;
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);

        Assert.Equal(PackageVisibilityResult.Applied, result);
        Assert.Equal(2, waits);
        Assert.Empty(attempts);
    }

    [Fact]
    public async Task A_system_app_is_never_retried()
    {
        var handler = new SetPackageHiddenCommandHandler(true);
        var result = await handler.ApplyAsync(true, () => PackageVisibilityResult.SystemApp,
            _ => throw new InvalidOperationException("Unexpected retry"), TestContext.Current.CancellationToken);
        Assert.Equal(PackageVisibilityResult.SystemApp, result);
    }

    [Fact]
    public async Task Failed_copy_freeze_is_bounded_and_reports_failure()
    {
        var attempts = 0;
        var handler = new SetPackageHiddenCommandHandler(true);
        var result = await handler.ApplyAsync(true, () =>
        {
            attempts++;
            Assert.True(attempts <= 21);
            return PackageVisibilityResult.Rejected;
        }, _ => Task.CompletedTask, TestContext.Current.CancellationToken);
        Assert.Equal(PackageVisibilityResult.Rejected, result);
        Assert.Equal(21, attempts);
    }

    [Fact]
    public async Task Cancelling_the_copy_stops_the_next_policy_change()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new SetPackageHiddenCommandHandler(true);
        var attempts = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.ApplyAsync(true, () =>
        {
            attempts++;
            return PackageVisibilityResult.Rejected;
        }, _ =>
        {
            cancellation.Cancel();
            return Task.CompletedTask;
        }, cancellation.Token));
        Assert.Equal(1, attempts);
    }
}
