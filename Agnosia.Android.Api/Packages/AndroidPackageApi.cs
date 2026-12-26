using Agnosia.Android.Api.Platform;
using Android.Content;
using Android.Content.PM;
using Android.Provider;
using AndroidUri = Android.Net.Uri;
using AndroidProcess = Android.OS.Process;
using JavaFile = Java.IO.File;
using JavaFileNotFoundException = Java.IO.FileNotFoundException;
using JavaIOException = Java.IO.IOException;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Api.Packages;

public static class AndroidPackageApi
{
    private const string StaleApkMessage = "APK изменился или приложение было обновлено. Обновите список и повторите.";

    public static bool CanRequestInstalls(Activity activity, string logTag)
    {
        return CanRequestInstalls((Context)activity, logTag);
    }

    public static bool CanRequestInstalls(Context context, string logTag)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return true;

        try
        {
            return context.PackageManager?.CanRequestPackageInstalls() == true;
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            Log.Warn(logTag, $"Failed to check package install access: {exception}");
            return false;
        }
    }

    public static bool TryOpenUnknownSourcesSettings(Activity activity, string logTag, Action<string> onError)
    {
        var intent = new Intent(Settings.ActionManageUnknownAppSources);
        intent.SetData(AndroidUri.Parse($"package:{activity.PackageName}"));
        if (AndroidIntentApi.TryStartActivity(
                activity,
                intent,
                logTag,
                "Android не смог открыть настройки установки APK.",
                out var error))
            return true;

        onError(error ?? "Android не смог открыть настройки установки APK.");
        return false;
    }

    public static bool TryResolveInstalledPackageSource(
        PackageManager? packageManager,
        string? packageName,
        out string? sourceDirectory,
        out string[] splitApks)
    {
        sourceDirectory = null;
        splitApks = [];
        if (packageManager is null || string.IsNullOrWhiteSpace(packageName)) return false;

        try
        {
            var app = packageManager.GetApplicationInfo(packageName, PackageInfoFlags.MatchDisabledComponents);
            if ((app.Flags & ApplicationInfoFlags.Installed) == 0 || string.IsNullOrWhiteSpace(app.SourceDir))
                return false;

            var parts = new List<string>();
            AddInstallParts(parts, app.SourceDir, app.SplitSourceDirs);

            if (!AreInstallPartsAvailable(parts)) return false;

            sourceDirectory = app.SourceDir;
            splitApks = app.SplitSourceDirs?.Where(path => !string.IsNullOrWhiteSpace(path)).ToArray() ?? [];
            return true;
        }
        catch (Exception exception) when (exception is PackageManager.NameNotFoundException
                                          || AndroidRecoverableException.IsMatch(exception))
        {
            return false;
        }
    }

    public static bool TryStartInstall(
        Activity activity,
        string? packageName,
        string? apkPath,
        string[]? splitApks,
        PendingIntent callbackPendingIntent,
        string logTag,
        Action<string> onError,
        Action<int>? onSessionCreated = null)
    {
        try
        {
            if (activity.PackageManager?.PackageInstaller is null)
            {
                onError("Android не смог подготовить пакет к установке.");
                return true;
            }

            var installParts =
                ResolveFreshInstallParts(activity.PackageManager, packageName, apkPath, splitApks, out var error);
            if (installParts is null)
            {
                onError(error ?? StaleApkMessage);
                return true;
            }

            var sources = installParts.Select(path => AndroidUri.FromFile(new JavaFile(path))
                ?? throw new StaleInstallSourceException(path)).ToArray();
            StartSessionInstall(activity, packageName, sources, callbackPendingIntent, logTag, onError, onSessionCreated);
            return true;
        }
        catch (PackageManager.NameNotFoundException)
        {
            onError(StaleApkMessage);
            return true;
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            Log.Warn(logTag, $"Failed to start package install: {exception}");
            onError("Android не разрешил начать установку пакета.");
            return true;
        }
    }

    public static bool TryStartUninstall(Activity activity, string? packageName, PendingIntent callbackPendingIntent)
    {
        if (activity.PackageManager?.PackageInstaller is null || string.IsNullOrWhiteSpace(packageName))
            return false;

        try
        {
            activity.PackageManager.PackageInstaller.Uninstall(packageName, callbackPendingIntent.IntentSender);
            return true;
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            Log.Warn(nameof(AndroidPackageApi), $"Failed to start uninstall for {packageName}: {exception}");
            return false;
        }
    }

    public static void StartSelectedApkInstall(Activity activity, string packageName, AndroidUri selectedApk,
        PendingIntent callback, string logTag, Action<string> onError,
        Func<bool> canCommit, CancellationToken cancellationToken)
    {
        if (selectedApk.Scheme != "content" || activity.PackageManager?.PackageInstaller is null)
        {
            onError("Android не смог открыть выбранный APK.");
            return;
        }
        StartSessionInstall(activity, packageName, [selectedApk], callback, logTag, onError, null,
            canCommit, cancellationToken);
    }

    private static void StartSessionInstall(
        Activity activity,
        string? packageName,
        IReadOnlyList<AndroidUri> installParts,
        PendingIntent callbackPendingIntent,
        string logTag,
        Action<string> onError,
        Action<int>? onSessionCreated,
        Func<bool>? canCommit = null,
        CancellationToken cancellationToken = default)
    {
        var packageInstaller = activity.PackageManager!.PackageInstaller;
        int sessionId;
        try
        {
            var sessionParams = new PackageInstaller.SessionParams(PackageInstallMode.FullInstall);
            if (!string.IsNullOrWhiteSpace(packageName)) sessionParams.SetAppPackageName(packageName);
            sessionId = packageInstaller.CreateSession(sessionParams);
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            Log.Warn(logTag, $"Failed to create install session: {exception}");
            onError("Android не смог создать сессию установки APK.");
            return;
        }

        Log.Info(logTag, $"Install session created. sessionId={sessionId}, package={packageName}, user={AndroidProcess.MyUserHandle()}, parts={installParts.Count}.");
        onSessionCreated?.Invoke(sessionId);
        _ = Task.Run(async () =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var session = packageInstaller.OpenSession(sessionId);

                var writtenParts = 0;
                foreach (var uri in installParts)
                {
                    if (uri.Scheme == "file" && uri.Path is { } path)
                    {
                        using var file = new JavaFile(path);
                        if (!file.Exists() || !file.CanRead()) throw new StaleInstallSourceException(path);
                    }
                    using var input = activity.ContentResolver?.OpenInputStream(uri)
                                      ?? throw new IOException("Failed to open APK.");

                    using var output = session.OpenWrite(Guid.NewGuid().ToString("N"), 0, -1);
                    if (canCommit is null) input.CopyTo(output);
                    else await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                    session.Fsync(output);
                    writtenParts++;
                }

                if (writtenParts == 0)
                    throw new InvalidOperationException("Android did not provide any APKs for installation.");

                Log.Info(logTag, $"Committing install session. sessionId={sessionId}, package={packageName}, parts={writtenParts}.");
                cancellationToken.ThrowIfCancellationRequested();
                if (canCommit?.Invoke() == false)
                {
                    packageInstaller.AbandonSession(sessionId);
                    activity.RunOnUiThread(() => onError("Состояние приложения изменилось. Выберите APK повторно."));
                    return;
                }
                cancellationToken.ThrowIfCancellationRequested();
                session.Commit(callbackPendingIntent.IntentSender);
            }
            catch (Exception exception)
            {
                try
                {
                    packageInstaller.AbandonSession(sessionId);
                }
                catch (Exception abandonException)
                {
                    Log.Warn(logTag, $"Failed to abandon install session {sessionId}: {abandonException}");
                }

                if (cancellationToken.IsCancellationRequested) return;
                if (IsStaleInstallSourceException(exception))
                {
                    Log.Warn(logTag, $"Package installation source became unavailable: {exception}");
                    activity.RunOnUiThread(() => onError(StaleApkMessage));
                    return;
                }

                Log.Error(logTag, $"Package installation failed: {exception}");
                activity.RunOnUiThread(() => onError("Android не смог прочитать APK для установки."));
            }
        });
    }

    private static List<string>? ResolveFreshInstallParts(
        PackageManager packageManager,
        string? packageName,
        string? apkPath,
        string[]? splitApks,
        out string? error)
    {
        error = null;
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(apkPath))
        {
            AddInstallParts(parts, apkPath, splitApks);
        }
        else if (!string.IsNullOrWhiteSpace(packageName))
        {
            try
            {
                var app = packageManager.GetApplicationInfo(packageName, PackageInfoFlags.MatchDisabledComponents);
                if ((app.Flags & ApplicationInfoFlags.Installed) == 0)
                {
                    error = StaleApkMessage;
                    return null;
                }

                AddInstallParts(parts, app.SourceDir, app.SplitSourceDirs);
            }
            catch (PackageManager.NameNotFoundException)
            {
                error = StaleApkMessage;
                return null;
            }
        }
        else
        {
            AddInstallParts(parts, apkPath, splitApks);
        }

        if (parts.Count == 0)
        {
            error = "Android не смог определить APK для установки.";
            return null;
        }

        if (!AreInstallPartsAvailable(parts))
        {
            error = StaleApkMessage;
            return null;
        }

        return parts;
    }

    private static void AddInstallParts(List<string> parts, string? sourcePath, IEnumerable<string>? splitPaths)
    {
        AddInstallPart(parts, sourcePath);
        if (splitPaths is null) return;

        foreach (var splitPath in splitPaths)
            AddInstallPart(parts, splitPath);
    }

    private static void AddInstallPart(List<string> parts, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path)) parts.Add(path);
    }

    private static bool AreInstallPartsAvailable(IReadOnlyList<string> parts)
    {
        foreach (var part in parts)
        {
            var file = new JavaFile(part);
            if (!file.Exists() || !file.CanRead()) return false;
        }

        return true;
    }

    private static bool IsStaleInstallSourceException(Exception exception)
    {
        return exception is StaleInstallSourceException
                   or JavaFileNotFoundException
                   or FileNotFoundException
               || (exception is JavaIOException javaIoException
                   && javaIoException.Message?.Contains("ENOENT", StringComparison.OrdinalIgnoreCase) == true)
               || (exception.InnerException is not null && IsStaleInstallSourceException(exception.InnerException));
    }

    private sealed class StaleInstallSourceException(string path)
        : IOException($"Install source is unavailable: {path}");
}
