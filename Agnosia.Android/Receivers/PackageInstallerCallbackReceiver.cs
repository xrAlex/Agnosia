using Agnosia.Android.Activities;
using Android.Content;
using Android.Content.PM;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Receivers;

[BroadcastReceiver(
    Name = "com.agnosia.app.PackageInstallerCallbackReceiver",
    Exported = false)]
[IntentFilter(
[
    AgnosiaActions.PackageInstallerCallback
], Categories = [Intent.CategoryDefault])]
public sealed class PackageInstallerCallbackReceiver : BroadcastReceiver
{
    private const string LogTag = "AgnosiaPkgCallback";

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent is null)
            return;

        if (context is not null) AgnosiaRuntime.Initialize(context);

        var status = (PackageInstallStatus)(intent.Extras?.GetInt(PackageInstaller.ExtraStatus) ??
                                            (int)PackageInstallStatus.Failure);
        Log.Info(LogTag, $"Broadcast callback status={status}.");

        if (context is null
            || !Guid.TryParse(intent.GetStringExtra(AndroidCommandContract.ExtraCommandCorrelationId), out var command)
            || intent.GetStringExtra(AndroidCommandContract.ExtraPackageInstallerOperation)
                != AndroidCommandContract.PackageInstallerOperationInstall
            || intent.GetStringExtra(AndroidCommandContract.ExtraCallbackPackage) is not { Length: > 0 } package
            || !intent.HasExtra(AndroidCommandContract.ExtraSourceVersionCode))
        {
            PackageInstallerCallbackCoordinator.Dispatch(intent);
            return;
        }
        if (status == PackageInstallStatus.PendingUserAction
            && PackageInstallerCallbackCoordinator.FindOwner(intent) is { } activity)
        {
            activity.HandlePackageInstallerCallback(new Intent(intent));
            return;
        }

        // A selected APK has no second session observer. Keep the receiver alive even if the
        // activity disappears between the terminal broadcast and applying the work policy.
        var version = intent.GetLongExtra(AndroidCommandContract.ExtraSourceVersionCode, -1);
        var app = context.ApplicationContext ?? context;
        var request = new Intent(intent);
        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(7));
                (Result code, Intent result) = await GetSelectedApkResultAsync(
                    app, request, package, version, status, timeout.Token);
                ActivityCommandResultReceiver.SignAndSend(app, request, command, AndroidCommandKind.InstallPackage, code, result);
                PackageInstallerCallbackCoordinator.FindOwner(request)?.CompleteSelectedApk(command, code, result);
            }
            catch (Exception ex) { Log.Warn(LogTag, $"Cannot return APK result: {ex.GetType().Name}."); }
            finally
            {
                request.Dispose();
                pending?.Finish();
            }
        });
    }

    private static async Task<(Result, Intent)> GetSelectedApkResultAsync(Context app, Intent request,
        string package, long version, PackageInstallStatus status, CancellationToken token)
    {
        if (status == PackageInstallStatus.PendingUserAction)
        {
            // Never bring up a confirmation from the background after the owner disappeared.
            var sessionId = request.GetIntExtra(PackageInstaller.ExtraSessionId, -1);
            try
            {
                if (sessionId >= 0) app.PackageManager?.PackageInstaller?.AbandonSession(sessionId);
            }
            catch (Exception ex) { Log.Warn(LogTag, $"Cannot abandon APK session: {ex.GetType().Name}."); }
            return (Result.Canceled, new Intent().PutExtra(AndroidCommandContract.ResultError,
                "Экран установки закрыт. Выберите APK повторно."));
        }
        if (status != PackageInstallStatus.Success)
            return (Result.Canceled, new Intent().PutExtra(AndroidCommandContract.ResultError,
                PackageInstallerFeedback.Failure(AndroidCommandContract.PackageInstallerOperationInstall,
                    status == PackageInstallStatus.FailureAborted, request.GetStringExtra(PackageInstaller.ExtraStatusMessage))));
        try
        {
            bool? wasHidden = request.HasExtra(AndroidCommandContract.ExtraSelectedApkWasHidden)
                ? request.GetBooleanExtra(AndroidCommandContract.ExtraSelectedApkWasHidden, false) : null;
            return await DummyActivity.FinishSelectedApkAsync(app, package, version, wasHidden, token);
        }
        catch (Exception ex)
        {
            Log.Warn(LogTag, $"Cannot finish APK isolation: {ex.GetType().Name}.");
            return (Result.Canceled, new Intent().PutExtra(AndroidCommandContract.ResultError,
                "APK установлен. Проверьте изоляцию приложения в рабочем профиле."));
        }
    }
}
