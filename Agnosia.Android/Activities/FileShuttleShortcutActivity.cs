using Agnosia.Android.Files;
using Agnosia.Models;
using Android.Content;
using Android.Content.PM;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Activities;

[Activity(
    Name = "com.agnosia.app.FileShuttleShortcutActivity",
    Theme = "@style/Agnosia.CommandFallbackTheme",
    Exported = false,
    ExcludeFromRecents = true,
    TaskAffinity = "",
    LaunchMode = LaunchMode.SingleTask)]
public sealed class FileShuttleShortcutActivity : Activity
{
    private const string LogTag = "AgnosiaFileShortcut";
    private readonly CancellationTokenSource _lifetime = new();
    private bool _started;
    private bool _resumed;
    private OperationResult? _prepared;
    private AlertDialog? _dialog;

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        // The user may have resumed the work profile without closing the previous error.
        if (_dialog is null && _prepared is null) return;
        DismissError();
        _prepared = null;
        _started = false;
    }

    protected override void OnResume()
    {
        base.OnResume();
        _resumed = true;
        if (_started)
        {
            CompleteWhenResumed();
            return;
        }

        _started = true;
        _ = PrepareAsync(_lifetime.Token);
    }

    protected override void OnPause()
    {
        _resumed = false;
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        DismissError();
        base.OnDestroy();
    }

    private void DismissError()
    {
        _dialog?.Dismiss();
        _dialog?.Dispose();
        _dialog = null;
    }

    private async Task PrepareAsync(CancellationToken token)
    {
        try
        {
            AgnosiaRuntime.Initialize(this);
            _prepared = await FileShuttleDocuments.PrepareAsync(this, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception exception)
        {
            Log.Warn(LogTag, $"File Shuttle preparation failed: {exception.GetType().Name}");
            _prepared = OperationResult.Failure("Не удалось подключить File Shuttle.");
        }

        if (!token.IsCancellationRequested) CompleteWhenResumed();
    }

    private void CompleteWhenResumed()
    {
        // Connecting the work profile can temporarily put its activity in front of us.
        if (!_resumed || IsFinishing || _prepared is not { } result) return;
        _prepared = null;
        if (result.Succeeded && AndroidIntentApi.TryStartActivity(this, FileShuttleDocuments.CreateIntent(),
                LogTag, "Не удалось открыть системное приложение Files.", out _))
        {
            Finish();
            return;
        }

        var message = result.Succeeded ? "Не удалось открыть системное приложение Files." : result.Message;
        using var builder = new AlertDialog.Builder(this, global::Android.Resource.Style.ThemeDeviceDefaultDialogAlert);
        builder.SetTitle("File Shuttle");
        builder.SetMessage($"{message}\n\nAgnosia → Модули → File Shuttle");
        builder.SetNegativeButton("Закрыть", (_, _) => Finish());
        if (PackageManager?.GetLaunchIntentForPackage(PackageName!) is { } launcher)
            builder.SetPositiveButton("Открыть Agnosia", (_, _) =>
            {
                AndroidIntentApi.TryStartActivity(this, launcher, LogTag, "Не удалось открыть Agnosia.", out _);
                Finish();
            });
        _dialog = builder.Create();
        if (_dialog is null)
        {
            Finish();
            return;
        }
        _dialog.CancelEvent += (_, _) => Finish();
        _dialog.Show();
    }
}
