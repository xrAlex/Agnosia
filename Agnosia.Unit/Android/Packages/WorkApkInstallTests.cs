using Agnosia.Android.Packages;
using Xunit;

namespace Agnosia.Unit.Android.Packages;

public sealed class WorkApkInstallTests
{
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
