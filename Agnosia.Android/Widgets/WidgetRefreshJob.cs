using Agnosia.Android.Infrastructure;
using Android.App.Job;
using Android.Content;
using Android.OS;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;
using Uri = Android.Net.Uri;

namespace Agnosia.Android.Widgets;

// Work profile only. Android holds the callback across process death and quiet
// mode. A device reboot loses transient extras; the parent's boot refresh
// registers them again. Only NotifyChange can trigger this job, never a timer.
[Service(Name = "com.agnosia.app.WidgetRefreshJob", Permission = "android.permission.BIND_JOB_SERVICE", Exported = false)]
public sealed class WidgetRefreshJob : JobService
{
    private const int JobId = 0x57C34;
    private const string Callback = AndroidCommandContract.ExtraWidgetProfileCallback;
    private static Uri Address => Uri.Parse($"content://{ProviderCommandProtocol.Authority}/widget-refresh")!;

    internal static bool Listen(Context context, PendingIntent callback, WidgetHideCallbacks? launch, bool renew)
    {
        if (context.GetSystemService(JobSchedulerService) is not JobScheduler scheduler) return false;
        if (renew || launch is null)
        {
            using var existing = scheduler.GetPendingJob(JobId);
            if (existing?.TransientExtras is { } current)
            {
                // A new launch can replace the job while an old OnStartJob is queued.
                // The current job, read under the listener lock, owns the newer callbacks.
                var sameProfile = callback.Equals(AndroidIntentExtras.ReadPendingIntent(current, Callback));
                if (!renew && sameProfile) return true;
                if (renew && !sameProfile) return false;
                if (renew) launch = ReadLaunch(current);
            }
        }
        using var extras = new Bundle();
        extras.PutParcelable(Callback, callback);
        if (launch is not null)
        {
            extras.PutString(AndroidCommandContract.ExtraCallbackLaunchId, launch.LaunchId);
            extras.PutParcelable(AndroidCommandContract.ExtraWidgetHideFailure, launch.Failure);
            extras.PutParcelable(AndroidCommandContract.ExtraWidgetHideConfirmed, launch.Success);
        }
        using var trigger = new JobInfo.TriggerContentUri(Address, TriggerContentUriFlags.None);
        using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(WidgetRefreshJob)));
        using var builder = new JobInfo.Builder(JobId, component);
        builder.SetTransientExtras(extras);
        builder.AddTriggerContentUri(trigger);
        builder.SetTriggerContentUpdateDelay(500);
        using var job = builder.Build();
        return job is not null && scheduler.Schedule(job) == JobScheduler.ResultSuccess;
    }

    internal static void Cancel(Context context) =>
        (context.GetSystemService(JobSchedulerService) as JobScheduler)?.Cancel(JobId);

    internal static PendingIntent? GetProfileCallback(Context context)
    {
        using var job = (context.GetSystemService(JobSchedulerService) as JobScheduler)?.GetPendingJob(JobId);
        return AndroidIntentExtras.ReadPendingIntent(job?.TransientExtras, Callback);
    }

    internal static WidgetHideCallbacks? GetLaunch(Context context, string launchId)
    {
        using var job = (context.GetSystemService(JobSchedulerService) as JobScheduler)?.GetPendingJob(JobId);
        var launch = ReadLaunch(job?.TransientExtras);
        return launch?.LaunchId == launchId ? launch : null;
    }

    private static WidgetHideCallbacks? ReadLaunch(Bundle? extras) =>
        extras?.GetString(AndroidCommandContract.ExtraCallbackLaunchId) is { Length: > 0 } id
            ? new(id, AndroidIntentExtras.ReadPendingIntent(extras, AndroidCommandContract.ExtraWidgetHideFailure),
                AndroidIntentExtras.ReadPendingIntent(extras, AndroidCommandContract.ExtraWidgetHideConfirmed))
            : null;

    internal static void NotifyChange(Context context)
    {
        try
        {
            using var job = (context.GetSystemService(JobSchedulerService) as JobScheduler)?.GetPendingJob(JobId);
            if (job is not null) context.ContentResolver?.NotifyChange(Address, null, (NotifyChangeFlags)0);
        }
        catch (Exception ex) { Log.Warn("AgnosiaWidget", $"Cannot signal widget change: {ex.GetType().Name}."); }
    }

    public override bool OnStartJob(JobParameters? parameters)
    {
        try
        {
            var callback = AndroidIntentExtras.ReadPendingIntent(parameters?.TransientExtras, Callback);
            if (callback is null || !WidgetProfileSignal.IsFromParent(this, callback)) return false;
            callback.Send();
            // Replacing this one-shot job with the same ID ends the old job.
            return WidgetProfileSignal.Listen(this, callback, renew: true, launch: ReadLaunch(parameters?.TransientExtras));
        }
        catch (PendingIntent.CanceledException) { return false; }
        catch (Exception ex)
        {
            Log.Warn("AgnosiaWidget", $"Widget refresh failed: {ex.GetType().Name}.");
            return false;
        }
    }

    public override bool OnStopJob(JobParameters? parameters) => false;
}
