using Agnosia.Android.Infrastructure;
using Agnosia.Android.Services;
using Android.Content;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Receivers;

[BroadcastReceiver(
    Name = "com.agnosia.app.LockFreezeStartupReceiver",
    Exported = true)]
[IntentFilter(
[
    Intent.ActionBootCompleted,
    Intent.ActionMyPackageReplaced,
    "android.intent.action.MANAGED_PROFILE_AVAILABLE",
    "android.intent.action.MANAGED_PROFILE_UNLOCKED"
])]
public sealed class LockFreezeStartupReceiver : BroadcastReceiver
{
    private const string LogTag = "AgnosiaLockFreezeStartup";

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null) return;

        try
        {
            AgnosiaRuntime.Initialize(context);
            if (!AgnosiaUtilities.IsProfileOwner(context))
            {
                if (intent?.Action is Intent.ActionBootCompleted or Intent.ActionMyPackageReplaced)
                {
                    var delivery = GoAsync();
                    var application = context.ApplicationContext ?? context;
                    _ = Task.Run(async () =>
                    {
                        try { await Widgets.AppWidgetCatalog.UpdateAsync(application, Widgets.WidgetRefresh.IfStale).ConfigureAwait(false); }
                        finally { delivery?.Finish(); }
                    });
                }
                return;
            }

            var action = intent?.Action ?? "<unknown>";
            try
            {
                AndroidStartup.EnforceWorkProfilePolicies(context);
            }
            catch (Exception exception)
            {
                Log.Warn(LogTag, $"Could not reapply work profile policies after {action}: {exception}");
            }

            var result = LockFreezeCleanupJobService.Schedule(context, action);
            Log.Info(LogTag, $"Lock-freeze cleanup fallback after {action}: {result}.");

            // Resuming paused work apps sends BOOT_COMPLETED without changing the device boot count.
            // Like an update, it can leave a same-boot session without its foreground service.
            if (action is Intent.ActionMyPackageReplaced or Intent.ActionBootCompleted)
                HiddenAppSessionMonitorService.ResumeMonitoringOnStartup(context);
            if (action == Intent.ActionBootCompleted)
            {
                var pending = GoAsync();
                var app = context.ApplicationContext ?? context;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        Widgets.WidgetRefreshJob.NotifyChange(app);
                        await WorkKeyboardRecovery.RestoreAfterBootAsync(app).ConfigureAwait(false);
                    }
                    finally { pending?.Finish(); }
                });
            }
        }
        catch (Exception exception)
        {
            Log.Warn(LogTag, $"Failed to recover isolation after system broadcast: {exception}");
        }
    }
}
