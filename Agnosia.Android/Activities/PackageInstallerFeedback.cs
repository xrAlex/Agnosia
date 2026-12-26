using Agnosia.Android.Api.Commands;

namespace Agnosia.Android.Activities;

internal static class PackageInstallerFeedback
{
    public static string Failure(string? operation, bool aborted, string? details)
    {
        if (operation == AndroidCommandContract.PackageInstallerOperationInstall && !aborted)
        {
            if (details?.Contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE", StringComparison.OrdinalIgnoreCase) == true)
                return "Подпись APK несовместима с установленным приложением. Выберите файл от того же разработчика.";
            if (details?.Contains("INSTALL_FAILED_VERSION_DOWNGRADE", StringComparison.OrdinalIgnoreCase) == true)
                return "Android не разрешил понизить версию. Выберите более новый APK.";
        }

        if (operation == AndroidCommandContract.PackageInstallerOperationInstall && !aborted
            && details?.Contains("INSTALL_FAILED_MISSING_SPLIT", StringComparison.OrdinalIgnoreCase) == true)
            return "Не хватает частей приложения. Выберите полный APK или скопируйте установленное приложение из личного профиля.";

        var message = (operation, aborted) switch
        {
            (AndroidCommandContract.PackageInstallerOperationUninstall, true) => "Удаление приложения отменено.",
            (AndroidCommandContract.PackageInstallerOperationInstall, true) => "Установка приложения отменена.",
            (AndroidCommandContract.PackageInstallerOperationUninstall, false) => "Android отклонил удаление приложения.",
            (AndroidCommandContract.PackageInstallerOperationInstall, false) => "Android отклонил установку приложения.",
            _ => "Android не завершил операцию с приложением."
        };

        return aborted || string.IsNullOrWhiteSpace(details) ? message : $"{message} {details}";
    }
}
