using Agnosia.Android.Providers;
using Agnosia.Models;
using Android.Content;
using Android.Content.PM;
using AndroidUri = Android.Net.Uri;
using StatFs = Android.OS.StatFs;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Commands;

internal sealed partial class AndroidAppCommandCoordinator
{
    public async Task<OperationResult> InstallWorkApkAsync(CancellationToken cancellationToken)
    {
        if (WorkProfileLaunchPreflight.GetPausedProfileError(commandRunner.CurrentActivity) is { } error)
            return OperationResult.Failure(error);

        using var picker = new Intent(Intent.ActionOpenDocument);
        picker.AddCategory(Intent.CategoryOpenable);
        picker.SetType("application/vnd.android.package-archive");
        var selection = await commandRunner.StartExternalActivityForResultAsync(picker, cancellationToken)
            .ConfigureAwait(false);
        if (selection.ResultCode != Result.Ok)
            return OperationResult.Failure(AndroidActivityResultApi.ExtractError(selection) ?? "Выбор APK отменён.");
        if (selection.Data?.Data is not { Scheme: "content" } document)
            return OperationResult.Failure("Android не предоставил доступ к выбранному APK.");

        var context = commandRunner.CurrentActivity;
        if (context.CacheDir?.AbsolutePath is not { } cache || context.PackageManager is not { } manager)
            return OperationResult.Failure("Android не смог подготовить установку APK.");
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(cache, "selected-apk", id + ".apk");
        AndroidUri? grant = null;
        string package;
        string? keyboard;
        OperationResult result;
        try
        {
            // The document provider can return different content on a second read. Inspect and
            // install the same private copy. Only this random file gets a temporary read grant.
            var archive = await Task.Run(() =>
            {
                StageSelectedApk(context, document, path, cancellationToken);
                return manager.GetPackageArchiveInfo(path, 0);
            }, cancellationToken).ConfigureAwait(false);
            if (archive?.ApplicationInfo is null || string.IsNullOrWhiteSpace(archive.PackageName))
                return OperationResult.Failure("Выберите один полный APK. Файл повреждён или содержит только часть приложения.");
            package = archive.PackageName;
            if (package == context.PackageName)
                return OperationResult.Failure("Обновите саму Agnosia через установщик Android в личном профиле.");
            var personalCopy = false;
            try
            {
                if (manager.GetApplicationInfo(package, PackageInfoFlags.MatchDisabledComponents) is { } app
                    && (app.Flags & ApplicationInfoFlags.Installed) != 0)
                {
                    if (AndroidWorkProfilePackageClassifier.IsSystemApp(app))
                        return OperationResult.Failure(WorkApkInstall.SystemAppError);
                    personalCopy = true;
                }
            }
            catch (PackageManager.NameNotFoundException) { }

            if (WorkProfileLaunchPreflight.GetPausedProfileError(commandRunner.CurrentActivity) is { } paused)
                return OperationResult.Failure(paused);
            grant = AndroidX.Core.Content.FileProvider.GetUriForFile(context, SelectedApkProvider.Authority, new Java.IO.File(path));
            using var install = new Intent(AgnosiaActions.InstallPackage);
            install.PutExtra(AndroidCommandContract.ExtraPackage, package);
            install.PutExtra(AndroidCommandContract.ExtraSelectedApkId, id);
            install.PutExtra(AndroidCommandContract.ExtraSelectedApkPersonalCopy, personalCopy);
            install.PutExtra(AndroidCommandContract.ExtraSourceVersionCode, archive.LongVersionCode);
            install.PutExtra(AndroidCommandContract.ExtraSourceVersionName, WorkApkInstall.VersionName(archive.VersionName));
            install.ClipData = ClipData.NewRawUri("APK", grant);
            install.AddFlags(ActivityFlags.GrantReadUriPermission);
            var response = await commandRunner.StartActivityForResultAsync(install, true, cancellationToken)
                .ConfigureAwait(false);
            result = AndroidActivityResultApi.ToPackageOperationResult(response, $"{package} установлен и изолирован в рабочем профиле.");
            if (!result.Succeeded) return result;
            keyboard = response.Data?.GetStringExtra(AndroidCommandContract.ExtraInputMethodId);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log.Warn(ActivityResultLogTag, $"Cannot prepare selected APK: {exception.GetType().Name}.");
            return OperationResult.Failure("Не удалось прочитать APK. Проверьте доступ к файлу и свободное место.");
        }
        finally
        {
            if (grant is not null)
            {
                try { context.RevokeUriPermission(grant, ActivityFlags.GrantReadUriPermission); }
                catch (Exception ex) { Log.Warn(ActivityResultLogTag, $"Cannot revoke APK grant: {ex.GetType().Name}."); }
            }
            DeleteStagedApk(path);
        }

        AndroidKnownWorkPackages.Remember(package);
        AndroidQueryCache.Shared.ClearAppInventoryQueries();
        if (keyboard is not null)
            return await PrepareCopiedKeyboardAsync(keyboard, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private static void StageSelectedApk(Context context, AndroidUri document, string path, CancellationToken token)
    {
        var directory = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Clean up interrupted transfers without touching another active picker.
        foreach (var file in directory.EnumerateFiles("*.apk"))
            if (file.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-1)) DeleteStagedApk(file.FullName);
        using var fs = new StatFs(directory.FullName);
        using var input = context.ContentResolver?.OpenInputStream(document)
            ?? throw new IOException("APK not readable.");
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        WorkApkInstall.Copy(input, output, fs.AvailableBytes / 2, token);
    }

    private static void DeleteStagedApk(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn(ActivityResultLogTag, $"Cannot delete cached APK: {ex.GetType().Name}.");
        }
    }
}
