using Agnosia.Models;
using Agnosia.Unit.TestDoubles;
using Agnosia.Unit.TestSupport;
using Xunit;

namespace Agnosia.Unit.ViewModels;

public sealed class DashboardWorkspaceSettingsTests
{
    [Fact]
    public async Task Sharing_is_opt_in_and_does_not_activate_file_shuttle()
    {
        var services = new TestPlatformServices { DashboardProfile = TestSnapshots.Dashboard() };
        var owner = TestWorkspaceFactory.Create(services, (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));
        await owner.EnsureInitializedAsync();
        Assert.True(owner.IsSharingToPersonalProfileDisabled);
        Assert.Empty(services.SavedSettings);

        owner.EnableSharingToPersonalProfileCommand.Execute(null);
        await owner.RefreshCommand.ExecuteAsync(null);
        await AsyncAssert.EventuallyAsync(() => services.SavedSettings.Count == 1, "Sharing opt-in should be saved.");
        var saved = Assert.Single(services.SavedSettings);
        Assert.True(saved.AllowSharingToPersonalProfile);
        Assert.False(saved.CrossProfileFileShuttleEnabled);

        services.DashboardProfile = services.DashboardProfile with { Settings = saved };
        await owner.RefreshCommand.ExecuteAsync(null);
        Assert.True(owner.AllowSharingToPersonalProfile);
        owner.DisableSharingToPersonalProfileCommand.Execute(null);
        await owner.RefreshCommand.ExecuteAsync(null);
        await AsyncAssert.EventuallyAsync(() => services.SavedSettings.Count == 2, "Sharing opt-out should be saved.");
        Assert.False(services.SavedSettings.Last().AllowSharingToPersonalProfile);
        Assert.False(services.SavedSettings.Last().CrossProfileFileShuttleEnabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Confirmed_work_profile_retry_dismisses_only_a_pending_sync(bool savedLocally)
    {
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            SaveSettingsHandler = (_, _) => Task.FromResult(savedLocally
                ? OperationResult.Success("Saved")
                : OperationResult.Failure("Local write failed")),
            SettingsSyncResult = OperationResult.Failure("Sync pending")
        };
        var owner = TestWorkspaceFactory.Create(services, (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));
        await owner.EnsureInitializedAsync();
        owner.LoggingEnabled = false;
        await owner.RefreshCommand.ExecuteAsync(null);
        await AsyncAssert.EventuallyAsync(() => owner.HasSettingsSaveError, "The save failed.");
        Assert.Equal(savedLocally ? "Sync pending" : "Local write failed", owner.SettingsSaveErrorMessage);

        services.DashboardProfile = services.DashboardProfile with { WorkProfileSettingsSynchronized = true };
        await owner.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(!savedLocally, owner.HasSettingsSaveError);
        if (!savedLocally) Assert.Equal("Local write failed", owner.SettingsSaveErrorMessage);
    }

    [Fact]
    public async Task Sync_failure_remains_visible_during_refresh_until_a_save_succeeds()
    {
        const string failure = "Настройки сохранены на устройстве, но рабочий профиль не подтвердил применение.";
        var services = new TestPlatformServices
        {
            DashboardProfile = TestSnapshots.Dashboard(),
            SettingsSyncResult = OperationResult.Failure(failure)
        };
        var owner = TestWorkspaceFactory.Create(services, (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));
        await owner.EnsureInitializedAsync();

        owner.LoggingEnabled = false;
        await owner.RefreshCommand.ExecuteAsync(null);
        await AsyncAssert.EventuallyAsync(() => owner.HasSettingsSaveError, "Sync failure should be shown in settings.");
        Assert.Equal(failure, owner.SettingsSaveErrorMessage);

        services.DashboardProfile = services.DashboardProfile with { Settings = Assert.Single(services.SavedSettings) };
        await owner.RefreshCommand.ExecuteAsync(null);
        Assert.False(owner.LoggingEnabled);
        Assert.Equal(failure, owner.SettingsSaveErrorMessage);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        services.SaveSettingsHandler = async (_, token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return OperationResult.Success("Ok");
        };
        services.SettingsSyncResult = OperationResult.Success("Ok");
        owner.LoggingEnabled = true;
        await owner.RefreshCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal(failure, owner.SettingsSaveErrorMessage);

        release.SetResult();
        await AsyncAssert.EventuallyAsync(() => !owner.HasSettingsSaveError, "Successful sync should clear the settings error.");
    }
}
