using Agnosia.Android.Packages;
using Xunit;

namespace Agnosia.Unit.Android.Packages;

public sealed class WorkApkInstallTests
{
    private static readonly WorkApkTarget Hidden = new(14, "1.4", 123, true, false, true, false);

    [Theory]
    [InlineData(true, true, false, "")]
    [InlineData(true, false, true, "")]
    [InlineData(false, false, false, "")]
    [InlineData(true, false, false, "изоляция выключена")]
    [InlineData(false, true, false, "изоляция включена")]
    public void Late_update_reports_current_isolation_without_overriding_it(
        bool original, bool hidden, bool awaitingHide, string difference)
    {
        var message = WorkApkInstall.UpdateMessage("org.test", original, hidden, awaitingHide);
        if (difference.Length == 0) Assert.Equal("org.test обновлён в рабочем профиле.", message);
        else Assert.Contains(difference, message);
    }

    [Fact]
    public void New_install_is_allowed_only_when_no_other_installation_is_affected()
    {
        Assert.Null(WorkApkInstall.CheckTarget(null, false, 1));
        Assert.Contains("Копировать", WorkApkInstall.CheckTarget(null, true, 1));
        Assert.Contains("Копировать", WorkApkInstall.CheckTarget(Hidden with { Installed = false }, true, 15));
        Assert.NotNull(WorkApkInstall.CheckTarget(Hidden with { Installed = false }, false, 15));
        Assert.DoesNotContain("→", WorkApkInstall.Confirmation("org.test", 1, null, null, false));
    }

    [Fact]
    public void Updates_keep_shared_and_work_only_profiles_distinct_in_the_confirmation()
    {
        var shared = WorkApkInstall.Confirmation("org.test", 15, "1.5", Hidden, true);
        Assert.Contains("Рабочий профиль", shared);
        Assert.Contains("org.test", shared);
        Assert.Contains("1.4 (14) → 1.5 (15)", shared);
        Assert.Contains("и в личном профиле", shared);
        var workOnly = WorkApkInstall.Confirmation("org.test", 15, null, Hidden, false);
        Assert.Contains("1.4 (14) → 15", workOnly);
        Assert.DoesNotContain("и в личном профиле", workOnly);
    }

    [Fact]
    public void Confirmation_is_invalidated_by_package_replacement_or_a_change_of_isolation()
    {
        Assert.Equal(Hidden, Hidden with { });
        Assert.NotEqual(Hidden, Hidden with { LastUpdateTime = 124 });
        Assert.NotEqual(Hidden, Hidden with { Version = 15 });
        Assert.NotEqual(Hidden, Hidden with { Hidden = false });
        Assert.NotEqual(Hidden, Hidden with { AwaitingHide = true });
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Hidden_and_visible_updates_do_not_allow_downgrades_or_changes_to_active_or_system_apps(
        bool hidden, bool shared)
    {
        var target = Hidden with { Hidden = hidden };
        Assert.Null(WorkApkInstall.CheckTarget(target, shared, 14));
        Assert.Null(WorkApkInstall.CheckTarget(target, shared, 15));
        Assert.Contains("ниже", WorkApkInstall.CheckTarget(target, shared, 13));
        Assert.Contains("заморозьте", WorkApkInstall.CheckTarget(target with { AwaitingHide = true }, shared, 15));
        Assert.Equal(WorkApkInstall.SystemAppError, WorkApkInstall.CheckTarget(target with { IsSystem = true }, shared, 15));
    }

    [Fact]
    public void Selected_file_is_copied_byte_for_byte_with_an_inclusive_space_limit()
    {
        var data = new byte[160_000];
        new Random(123).NextBytes(data);
        using var source = new MemoryStream(data);
        using var target = new MemoryStream();
        WorkApkInstall.Copy(source, target, data.Length, TestContext.Current.CancellationToken);
        Assert.Equal(data, target.ToArray());
    }

    [Fact]
    public void Empty_oversized_and_canceled_files_do_not_proceed_to_installation()
    {
        using var target = new MemoryStream();
        using var source = new MemoryStream([1, 2]);
        Assert.Throws<IOException>(() => WorkApkInstall.Copy(source, target, 1, TestContext.Current.CancellationToken));
        Assert.Throws<InvalidDataException>(() => WorkApkInstall.Copy(source, target, 10, TestContext.Current.CancellationToken));
        source.Position = 0;
        Assert.Throws<OperationCanceledException>(() => WorkApkInstall.Copy(source, target, 10, new CancellationToken(true)));
        Assert.Equal(0, target.Length);
    }

    [Fact]
    public void Untrusted_version_name_cannot_insert_new_confirmation_lines_or_direction_overrides()
    {
        Assert.Equal("1.0", WorkApkInstall.VersionName("1.\n\u202e\u2028\r0"));
        Assert.Equal(64, WorkApkInstall.VersionName(new string('X', 500)).Length);
        Assert.Equal("", WorkApkInstall.VersionName(null));
    }
}
