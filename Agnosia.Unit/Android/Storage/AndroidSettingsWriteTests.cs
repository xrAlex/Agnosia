using Agnosia.Android.Api.Storage;
using Agnosia.Android.Storage;
using Agnosia.Models;
using Xunit;

namespace Agnosia.Unit.Android.Storage;

public sealed class AndroidSettingsWriteTests
{
    private static readonly AppSettingsSnapshot Settings = AppSettingsSnapshot.Default with
    {
        DisableVpnBeforeWorkLaunch = true,
        EnableVpnAfterWorkFreeze = true,
        CrossProfileFileShuttleEnabled = true,
        ShowAllApps = true,
        LoggingEnabled = false,
        VpnAfterWorkFreezeClient = VpnAutomationClientKind.Tunguska,
        TunguskaAutomationToken = " test "
    };

    [Fact]
    public void Dashboard_save_leaves_module_values_and_pending_retries_untouched()
    {
        var (booleans, strings) = AndroidSettingsWrite.Create(Settings, includeModuleSettings: false);

        Assert.DoesNotContain(StorageKeys.DisableVpnBeforeWorkLaunch, booleans.Keys);
        Assert.DoesNotContain(StorageKeys.EnableVpnAfterWorkFreeze, booleans.Keys);
        Assert.DoesNotContain(StorageKeys.CrossProfileFileShuttleEnabled, booleans.Keys);
        Assert.DoesNotContain(PendingBooleanSettingsSync.Key(StorageKeys.DisableVpnBeforeWorkLaunch), strings.Keys);
        Assert.DoesNotContain(PendingBooleanSettingsSync.Key(StorageKeys.CrossProfileFileShuttleEnabled), strings.Keys);
        Assert.True(booleans[StorageKeys.ShowAllApps]);
        Assert.False(booleans[StorageKeys.LoggingEnabled]);
        Assert.Equal("false", strings[PendingBooleanSettingsSync.Key(StorageKeys.LoggingEnabled)]);
        Assert.Equal("Tunguska", strings[StorageKeys.VpnAfterWorkFreezeClient]);
        Assert.Equal("test", strings[StorageKeys.TunguskaAutomationToken]);
    }

    [Fact]
    public void New_work_profile_starts_with_current_preferences_even_after_the_old_profile_acknowledged_them()
    {
        var pending = AndroidSettingsWrite.ForNewWorkProfile((_, fallback) => !fallback);

        Assert.Equal("true", pending[PendingBooleanSettingsSync.Key(StorageKeys.DisableVpnBeforeWorkLaunch)]);
        Assert.Equal("true", pending[PendingBooleanSettingsSync.Key(StorageKeys.CrossProfileFileShuttleEnabled)]);
        Assert.Equal("false", pending[PendingBooleanSettingsSync.Key(StorageKeys.LoggingEnabled)]);
        Assert.Equal("false", pending[PendingBooleanSettingsSync.Key(StorageKeys.RiskEngineEnabled)]);
        Assert.Equal(4, pending.Count);
    }

    [Fact]
    public void A_first_install_with_defaults_requires_no_extra_work_profile_commands()
    {
        Assert.Empty(AndroidSettingsWrite.ForNewWorkProfile((_, fallback) => fallback));
    }

    [Fact]
    public void Full_snapshot_still_includes_module_values_and_work_profile_updates()
    {
        var (booleans, strings) = AndroidSettingsWrite.Create(Settings, includeModuleSettings: true);

        Assert.True(booleans[StorageKeys.DisableVpnBeforeWorkLaunch]);
        Assert.True(booleans[StorageKeys.EnableVpnAfterWorkFreeze]);
        Assert.True(booleans[StorageKeys.CrossProfileFileShuttleEnabled]);
        Assert.Equal("true", strings[PendingBooleanSettingsSync.Key(StorageKeys.DisableVpnBeforeWorkLaunch)]);
        Assert.Equal("true", strings[PendingBooleanSettingsSync.Key(StorageKeys.CrossProfileFileShuttleEnabled)]);
    }
}
