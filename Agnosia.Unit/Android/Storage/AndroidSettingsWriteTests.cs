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
    public void Wg_tunnel_settings_are_private_to_the_personal_profile_and_omitted_from_diagnostics()
    {
        var settings = Settings with { WgTunnelKey = " sample-key ", WgTunnelName = " Example VPN " };
        var (_, strings) = AndroidSettingsWrite.Create(settings, true, true);
        Assert.Equal("sample-key", strings[StorageKeys.WgTunnelKey]);
        Assert.Equal("Example VPN", strings[StorageKeys.WgTunnelName]);
        Assert.Equal("test", strings[StorageKeys.TunguskaAutomationToken]);
        Assert.DoesNotContain(PendingBooleanSettingsSync.Key(StorageKeys.WgTunnelKey), strings.Keys);
        Assert.DoesNotContain(PendingBooleanSettingsSync.Key(StorageKeys.WgTunnelName), strings.Keys);
        Assert.DoesNotContain("sample-key", settings.ToString());
        Assert.DoesNotContain("Example VPN", settings.ToString());
        Assert.DoesNotContain("test", settings.ToString());
    }

    [Fact]
    public void Dashboard_save_leaves_module_values_and_pending_retries_untouched()
    {
        var (booleans, strings) = AndroidSettingsWrite.Create(Settings, includeModuleSettings: false, loggingChanged: true);

        Assert.DoesNotContain(StorageKeys.DisableVpnBeforeWorkLaunch, booleans.Keys);
        Assert.DoesNotContain(StorageKeys.EnableVpnAfterWorkFreeze, booleans.Keys);
        Assert.DoesNotContain(StorageKeys.VpnAutoRestoreEnabled, booleans.Keys);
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
    public void Work_to_personal_sharing_requires_opt_in_and_syncs_both_directions_of_the_switch()
    {
        const string key = StorageKeys.AllowSharingToPersonalProfile;
        Assert.False(AppSettingsSnapshot.Default.AllowSharingToPersonalProfile);
        Assert.False(AndroidSettingsWrite.WorkProfileDefaults[key]);
        foreach (var enabled in new[] { true, false })
        {
            var settings = AppSettingsSnapshot.Default with { AllowSharingToPersonalProfile = enabled };
            var (values, pending) = AndroidSettingsWrite.Create(settings, false, false, sharingChanged: true);
            Assert.Equal(enabled, values[key]);
            Assert.Equal(enabled ? "true" : "false", pending[PendingBooleanSettingsSync.Key(key)]);
            Assert.DoesNotContain(StorageKeys.CrossProfileFileShuttleEnabled, values.Keys);
            Assert.DoesNotContain(PendingBooleanSettingsSync.Key(StorageKeys.CrossProfileFileShuttleEnabled), pending.Keys);
        }
    }

    [Fact]
    public void Local_preferences_do_not_enqueue_unchanged_logging_or_replace_pending_values()
    {
        var (_, strings) = AndroidSettingsWrite.Create(Settings, includeModuleSettings: false, loggingChanged: false);

        Assert.DoesNotContain(PendingBooleanSettingsSync.Key(StorageKeys.LoggingEnabled), strings.Keys);
        Assert.DoesNotContain(PendingBooleanSettingsSync.Key(StorageKeys.AllowSharingToPersonalProfile), strings.Keys);
        Assert.Equal(Settings.Theme.ToString(), strings[StorageKeys.AppTheme]);
        Assert.Equal(Settings.CommandTransport.ToString(), strings[StorageKeys.CommandTransportPreference]);
    }

    [Fact]
    public void New_work_profile_starts_with_current_preferences_even_after_the_old_profile_acknowledged_them()
    {
        var (booleans, pending) = AndroidSettingsWrite.ForNewWorkProfile((_, fallback) => !fallback);

        Assert.False(booleans[StorageKeys.LockdownEnabled]);
        Assert.Equal("true", pending[PendingBooleanSettingsSync.Key(StorageKeys.DisableVpnBeforeWorkLaunch)]);
        Assert.Equal("true", pending[PendingBooleanSettingsSync.Key(StorageKeys.CrossProfileFileShuttleEnabled)]);
        Assert.Equal("false", pending[PendingBooleanSettingsSync.Key(StorageKeys.LoggingEnabled)]);
        Assert.Equal("false", pending[PendingBooleanSettingsSync.Key(StorageKeys.RiskEngineEnabled)]);
        Assert.Equal("true", pending[PendingBooleanSettingsSync.Key(StorageKeys.AllowSharingToPersonalProfile)]);
        Assert.Equal(5, pending.Count);
    }

    [Fact]
    public void A_first_install_with_defaults_requires_no_extra_work_profile_commands()
    {
        var (booleans, pending) = AndroidSettingsWrite.ForNewWorkProfile((_, fallback) => fallback);

        Assert.Empty(booleans);
        Assert.Empty(pending);
    }

    [Fact]
    public void Replacing_a_profile_resets_its_lockdown_indicator_without_enabling_a_new_vpn()
    {
        var (booleans, pending) = AndroidSettingsWrite.ForNewWorkProfile(
            (name, fallback) => name == StorageKeys.LockdownEnabled || fallback);

        var reset = Assert.Single(booleans);
        Assert.Equal(StorageKeys.LockdownEnabled, reset.Key);
        Assert.False(reset.Value);
        Assert.Empty(pending);

        var (saved, _) = AndroidSettingsWrite.Create(Settings, includeModuleSettings: true, loggingChanged: false);
        Assert.DoesNotContain(StorageKeys.LockdownEnabled, saved.Keys);
    }

    [Fact]
    public void Full_snapshot_still_includes_module_values_and_work_profile_updates()
    {
        var (booleans, strings) = AndroidSettingsWrite.Create(Settings, includeModuleSettings: true, loggingChanged: false);

        Assert.True(booleans[StorageKeys.DisableVpnBeforeWorkLaunch]);
        Assert.True(booleans[StorageKeys.VpnAutoRestoreEnabled]);
        Assert.True(booleans[StorageKeys.CrossProfileFileShuttleEnabled]);
        Assert.Equal("false", strings[PendingBooleanSettingsSync.Key(StorageKeys.LoggingEnabled)]);
        Assert.Equal("true", strings[PendingBooleanSettingsSync.Key(StorageKeys.DisableVpnBeforeWorkLaunch)]);
        Assert.Equal("true", strings[PendingBooleanSettingsSync.Key(StorageKeys.CrossProfileFileShuttleEnabled)]);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    public void Migration_preserves_explicit_disconnect_only_but_not_the_old_module_off_state(
        bool enabled, bool legacyRestore, bool expected)
    {
        Assert.Equal(expected, AndroidSettingsWrite.LegacyVpnAutoRestore((name, _) =>
            name == StorageKeys.DisableVpnBeforeWorkLaunch ? enabled : legacyRestore));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Restore_preference_is_local_and_independent_of_the_module(bool moduleEnabled)
    {
        Assert.True(AppSettingsSnapshot.Default.EnableVpnAfterWorkFreeze);
        var (values, pending) = AndroidSettingsWrite.Create(Settings with
        {
            DisableVpnBeforeWorkLaunch = moduleEnabled,
            EnableVpnAfterWorkFreeze = false
        }, includeModuleSettings: true, loggingChanged: false);

        Assert.False(values[StorageKeys.VpnAutoRestoreEnabled]);
        Assert.Equal(moduleEnabled, values[StorageKeys.DisableVpnBeforeWorkLaunch]);
        Assert.DoesNotContain(PendingBooleanSettingsSync.Key(StorageKeys.VpnAutoRestoreEnabled), pending.Keys);
    }
}
