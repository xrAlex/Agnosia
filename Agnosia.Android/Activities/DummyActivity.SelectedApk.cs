using Agnosia.Android.Infrastructure;
using Agnosia.Android.Providers;
using Agnosia.Android.Services;
using Android.Content;
using Android.Content.PM;

namespace Agnosia.Android.Activities;

public sealed partial class DummyActivity
{
    private bool _preserveSelectedApkCallback;

    internal void CompleteSelectedApk(Guid command, Result code, Intent signedResult)
    {
        RunOnUiThread(() =>
        {
            if (IsDestroyed || _finishRequested || command != _commandCorrelationId) return;
            _finishRequested = true;
            ReleasePackageInstallerCallback();
            SetResult(code, signedResult);
            Finish();
        });
    }

    // The installer can outlive the activity. Its receiver owns the work policy until completion.
    internal static async Task<(Result Code, Intent Data)> FinishSelectedApkAsync(
        Context context, string package, long version, bool? wasHidden, CancellationToken token)
    {
        var data = new Intent();
        var manager = AndroidSystemApi.GetDevicePolicyManager(context);
        var info = context.PackageManager?.GetPackageInfo(package, AndroidSystemApi.GetInstalledApplicationFlags());
        if (manager is null || !manager.IsProfileOwnerApp(context.PackageName) || package == context.PackageName
            || info?.LongVersionCode != version || info.ApplicationInfo is not { } app
            || (app.Flags & ApplicationInfoFlags.Installed) == 0)
            return (Result.Canceled, data.PutExtra(AndroidCommandContract.ResultError,
                "Рабочий профиль не подтвердил установленную версию APK."));

        AndroidQueryCache.Shared.ClearAppInventoryQueries();
        var admin = AgnosiaUtilities.GetAdminComponent(context, AdminReceiverType);
        if (wasHidden is { } original)
        {
            // An update never clears or reapplies policy. The user may have changed isolation
            // after Commit, including while Android was waiting for the second confirmation.
            var message = WorkApkInstall.UpdateMessage(package, original, manager.IsApplicationHidden(admin, package),
                HiddenAppSessionMonitorService.GetPackagesAwaitingHide().Contains(package));
            return (Result.Ok, data.PutExtra(AndroidCommandContract.ResultMessage, message));
        }
        var keyboard = await AndroidKeyboardApi.FindRestoredKeyboardAsync(context, package, token).ConfigureAwait(false);
        if (keyboard is not null)
            return (Result.Ok, data.PutExtra(AndroidCommandContract.ExtraInputMethodId, keyboard));

        // If another operation owns the gate, the persistent monitor can acquire it later.
        HiddenAppSessionConcurrency.TryEnterOperation(out var lease);
        using (lease)
        {
            if (lease is not null && AndroidPolicyApi.TrySetApplicationHidden(manager, admin, package, true, LogTag, out _))
            {
                HiddenAppSessionMonitorService.CompletePackage(context, package, true);
                AndroidQueryCache.Shared.ClearAppInventoryQueries();
                return (Result.Ok, data);
            }
            var pending = HiddenAppSessionMonitorService.ReserveTemporaryVisibility(context, package, package);
            HiddenAppSessionMonitorService.CompleteTemporaryVisibility(context, pending.SessionId, false);
            return (Result.Canceled, data.PutExtra(AndroidCommandContract.ResultError,
                "APK установлен. Изоляция пока не включена. Agnosia повторит попытку."));
        }
    }

    private async Task InstallSelectedApkAsync(Intent intent, CancellationToken token)
    {
        var package = intent.GetStringExtra(AndroidCommandContract.ExtraPackage);
        var version = intent.GetLongExtra(AndroidCommandContract.ExtraSourceVersionCode, -1);
        var name = intent.GetStringExtra(AndroidCommandContract.ExtraSourceVersionName);
        var uri = SelectedApkProvider.ReadGrantedUri(intent);
        if (!_isProfileOwner || uri is null || string.IsNullOrWhiteSpace(package) || package == PackageName
            || version < 0 || intent.HasExtra(AndroidCommandContract.ExtraApk))
        {
            FinishWithError("Рабочий профиль не получил доступ к выбранному APK.");
            return;
        }
        var personalCopy = intent.GetBooleanExtra(AndroidCommandContract.ExtraSelectedApkPersonalCopy, false);
        var target = FindApkTarget(package);
        if (WorkApkInstall.CheckTarget(target, personalCopy, version) is { } error)
        {
            FinishWithError(error);
            return;
        }

        var command = _commandCorrelationId;
        var action = target is null ? "Установить" : target.Version == version ? "Переустановить" : "Обновить";
        var accepted = await ConfirmSelectedApkAsync($"{action} APK?",
            WorkApkInstall.Confirmation(package, version, name, target, personalCopy), action, token);
        if (_finishRequested || command != _commandCorrelationId || token.IsCancellationRequested) return;
        if (!accepted)
        {
            FinishWithError("Установка APK отменена.");
            return;
        }
        if (FindApkTarget(package) != target)
        {
            FinishWithError("Состояние приложения изменилось. Выберите APK повторно.");
            return;
        }

        var deadline = intent.GetLongExtra(AndroidCommandContract.ExtraSelectedApkDeadline, 0);
        // Leave a margin for delivering the signed result to the personal activity.
        var remaining = deadline - global::Android.OS.SystemClock.ElapsedRealtime() - 2000;
        if (remaining <= 0)
        {
            FinishWithError("Время подтверждения истекло. Выберите APK повторно.");
            return;
        }
        var callback = RegisterPackageInstallerCallback(package, AndroidCommandContract.PackageInstallerOperationInstall,
            selectedApk: new SelectedApkCallback(version, command,
                AndroidIntentExtras.ReadPendingIntent(intent, AndroidCommandContract.ExtraCommandResultCallback),
                target?.Hidden));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        _packageInstallRecoveryCancellation = lifetime;
        lifetime.CancelAfter(TimeSpan.FromMilliseconds(remaining));
        try
        {
            // Only accept a result for this session. Package presence alone can be due to a
            // simultaneous install in another profile or a pre-existing copy.
            AndroidPackageApi.StartSelectedApkInstall(this, package, uri, callback, LogTag, FinishWithError,
                () => global::Android.OS.SystemClock.ElapsedRealtime() < deadline && FindApkTarget(package) == target,
                lifetime.Token);
            await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            if (!_finishRequested && !token.IsCancellationRequested && command == _commandCorrelationId)
            {
                _preserveSelectedApkCallback = true;
                FinishWithError("Android не подтвердил установку вовремя. Обновите список приложений, чтобы проверить результат.");
            }
        }
        finally
        {
            if (ReferenceEquals(_packageInstallRecoveryCancellation, lifetime)) _packageInstallRecoveryCancellation = null;
        }
    }

    private WorkApkTarget? FindApkTarget(string package)
    {
        var manager = PackageManager ?? throw new InvalidOperationException("Package manager unavailable.");
        PackageInfo? info;
        try { info = manager.GetPackageInfo(package, AndroidSystemApi.GetInstalledApplicationFlags()); }
        catch (PackageManager.NameNotFoundException) { return null; }
        if (info?.ApplicationInfo is not { } app || _policyManager is null)
            throw new InvalidOperationException("Work package state unavailable.");
        var installed = (app.Flags & ApplicationInfoFlags.Installed) != 0;
        var admin = AgnosiaUtilities.GetAdminComponent(this, AdminReceiverType);
        return new WorkApkTarget(info.LongVersionCode, info.VersionName ?? string.Empty, info.LastUpdateTime,
            installed, AndroidWorkProfilePackageClassifier.IsSystemApp(app),
            installed && _policyManager.IsApplicationHidden(admin, package),
            installed && HiddenAppSessionMonitorService.GetPackagesAwaitingHide().Contains(package));
    }

    private async Task<bool> ConfirmSelectedApkAsync(string title, string message, string action, CancellationToken token)
    {
        var confirmed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var builder = new AlertDialog.Builder(this, global::Android.Resource.Style.ThemeDeviceDefaultDialogAlert);
        builder.SetTitle(title);
        builder.SetMessage(message);
        builder.SetNegativeButton("Отмена", (_, _) => confirmed.TrySetResult(false));
        builder.SetPositiveButton(action, (_, _) => confirmed.TrySetResult(true));
        using var dialog = builder.Create() ?? throw new InvalidOperationException("Cannot create APK confirmation.");
        dialog.CancelEvent += (_, _) => confirmed.TrySetResult(false);
        dialog.Show();
        try
        {
            return await confirmed.Task.WaitAsync(TimeSpan.FromMinutes(2), token);
        }
        catch (TimeoutException) { return false; }
        finally
        {
            if (dialog.IsShowing) dialog.Dismiss();
        }
    }
}
