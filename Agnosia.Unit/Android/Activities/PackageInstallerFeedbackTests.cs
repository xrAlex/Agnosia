using Agnosia.Android.Activities;
using Agnosia.Android.Api.Commands;
using Xunit;

namespace Agnosia.Unit.Android.Activities;

public sealed class PackageInstallerFeedbackTests
{
    [Theory]
    [InlineData("INSTALL_FAILED_UPDATE_INCOMPATIBLE: signatures do not match", "Подпись APK")]
    [InlineData("INSTALL_FAILED_VERSION_DOWNGRADE: version code 1", "понизить версию")]
    public void Update_conflicts_are_explained_without_recommending_deletion(string details, string expected)
    {
        var error = PackageInstallerFeedback.Failure(AndroidCommandContract.PackageInstallerOperationInstall, false, details);
        Assert.Contains(expected, error);
        Assert.DoesNotContain("удал", error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Установка приложения отменена.",
            PackageInstallerFeedback.Failure(AndroidCommandContract.PackageInstallerOperationInstall, true, details));
    }

    [Fact]
    public void Canceled_removal_is_not_reported_as_failed_installation()
    {
        var message = PackageInstallerFeedback.Failure(
            AndroidCommandContract.PackageInstallerOperationUninstall, true, "DELETE_FAILED_ABORTED: Cancelled by user");

        Assert.Equal("Удаление приложения отменено.", message);
    }

    [Fact]
    public void Canceled_installation_is_distinct_from_removal()
    {
        var message = PackageInstallerFeedback.Failure(
            AndroidCommandContract.PackageInstallerOperationInstall, true, "INSTALL_FAILED_ABORTED: User rejected permissions");

        Assert.Equal("Установка приложения отменена.", message);
    }

    [Fact]
    public void Missing_split_explains_how_to_install_a_complete_package()
    {
        var message = PackageInstallerFeedback.Failure(AndroidCommandContract.PackageInstallerOperationInstall,
            false, "INSTALL_FAILED_MISSING_SPLIT: Missing split for example");
        Assert.Contains("полный APK", message);
        Assert.Contains("скопируйте", message);
    }

    [Fact]
    public void Actual_failures_keep_the_diagnostic_for_the_original_action()
    {
        Assert.Equal("Android отклонил удаление приложения. DELETE_FAILED_DEVICE_POLICY_MANAGER",
            PackageInstallerFeedback.Failure(
                AndroidCommandContract.PackageInstallerOperationUninstall, false, "DELETE_FAILED_DEVICE_POLICY_MANAGER"));
        Assert.Equal("Android отклонил установку приложения. INSTALL_FAILED_INSUFFICIENT_STORAGE",
            PackageInstallerFeedback.Failure(
                AndroidCommandContract.PackageInstallerOperationInstall, false, "INSTALL_FAILED_INSUFFICIENT_STORAGE"));
        Assert.Equal("Android отклонил удаление приложения.",
            PackageInstallerFeedback.Failure(AndroidCommandContract.PackageInstallerOperationUninstall, false, "  "));
        Assert.Equal("Android не завершил операцию с приложением.",
            PackageInstallerFeedback.Failure(null, false, null));
    }
}
