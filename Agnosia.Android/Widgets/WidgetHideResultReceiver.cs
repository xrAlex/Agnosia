using Agnosia.Android.Infrastructure;
using Agnosia.Android.Services;
using Android.Content;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Widgets;

internal sealed record WidgetHideCallbacks(string LaunchId, PendingIntent? Failure, PendingIntent? Success);

// Widget-only confirmations also cover replaced sessions, which intentionally
// do not restore VPN ownership. Neither callback can acknowledge a VPN operation.
[BroadcastReceiver(Name = "com.agnosia.app.WidgetHideResultReceiver", Exported = false)]
public sealed class WidgetHideResultReceiver : BroadcastReceiver
{
    private const string Failed = "com.agnosia.app.WIDGET_HIDE_FAILED";
    private const string Confirmed = "com.agnosia.app.WIDGET_HIDE_CONFIRMED";
    private static readonly Lock Sync = new();
    private static readonly Dictionary<string, WidgetHideCallbacks> Signals = new(StringComparer.Ordinal);

    internal static void Attach(Context context, Intent request, string package, string launchId)
    {
        try
        {
            if (ServiceRegistry.GetRequiredService<CommandAccessCoordinator>().UseLegacyProfileRoute) return;
            var snapshot = new WidgetStore(context).ReadSnapshot();
            if (snapshot?.Find(WidgetProfile.StoredSerial, package) is null) return;
            WidgetProfileSignal.Attach(request, context, snapshot.ProfileSerial);
            Add(AndroidCommandContract.ExtraWidgetHideFailure, Failed);
            Add(AndroidCommandContract.ExtraWidgetHideConfirmed, Confirmed);

            void Add(string extra, string action)
            {
                using var intent = new Intent(context, typeof(WidgetHideResultReceiver));
                intent.SetAction(action);
                intent.SetData(global::Android.Net.Uri.Parse($"agnosia-widget://hide/{snapshot.ProfileSerial}/{package}/{launchId}"));
                intent.PutExtra("serial", snapshot.ProfileSerial);
                intent.PutExtra("package", package);
                intent.PutExtra("launch", launchId);
                var callback = PendingIntent.GetBroadcast(context, 0, intent,
                    PendingIntentFlags.OneShot | PendingIntentFlags.Immutable);
                if (callback is not null) request.PutExtra(extra, callback);
            }
        }
        catch (Exception ex) { Log.Warn("AgnosiaWidget", $"Hide callbacks unavailable: {ex.GetType().Name}."); }
    }

    // Retain replaced launches until they finish. Only the latest pair also
    // needs to survive a work-process restart in the system's transient extras.
    internal static void Remember(Context context, Intent? request)
    {
        try
        {
            if (AndroidIntentExtras.ReadParentCallbackLaunchId(request) is not { Length: > 0 } launchId) return;
            var failure = AndroidIntentExtras.ReadPendingIntent(request, AndroidCommandContract.ExtraWidgetHideFailure);
            var success = AndroidIntentExtras.ReadPendingIntent(request, AndroidCommandContract.ExtraWidgetHideConfirmed);
            if (failure is null && success is null) return;
            if (failure is not null && !WidgetProfileSignal.IsFromParent(context, failure)) return;
            if (success is not null && !WidgetProfileSignal.IsFromParent(context, success)) return;
            var launch = new WidgetHideCallbacks(launchId, failure, success);
            lock (Sync)
            {
                if (Signals.Count >= 16) Signals.Remove(Signals.Keys.First());
                Signals[launchId] = launch;
            }
            WidgetProfileSignal.Register(context, request?.Extras, launch: launch);
        }
        catch (Exception ex) { Log.Warn("AgnosiaWidget", $"Invalid hide callback: {ex.GetType().Name}."); }
    }

    internal static void OnHideAttempt(Context context, HiddenAppPendingHideState pending, HiddenAppHideAttemptResult outcome)
    {
        var launchId = pending.Session.ParentCallbackLaunchId;
        if (string.IsNullOrEmpty(launchId) || outcome == HiddenAppHideAttemptResult.Failed && pending.FailedAttempts > 0)
            return;
        WidgetHideCallbacks? signals;
        lock (Sync)
        {
            if (outcome == HiddenAppHideAttemptResult.Failed) Signals.TryGetValue(launchId, out signals);
            else Signals.Remove(launchId, out signals);
        }
        try
        {
            signals ??= WidgetRefreshJob.GetLaunch(context, launchId);
            var callback = outcome switch
            {
                HiddenAppHideAttemptResult.ConfirmedHidden => signals?.Success,
                HiddenAppHideAttemptResult.Failed => signals?.Failure,
                _ => null
            };
            if (callback is not null)
            {
                callback.Send();
                return;
            }
        }
        catch (Exception ex) { Log.Warn("AgnosiaWidget", $"Hide callback not delivered: {ex.GetType().Name}."); }
        // Missing app, replaced launch, or lost callback. Ask for a signed read.
        WidgetRefreshJob.NotifyChange(context);
    }

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent?.Action is not (Failed or Confirmed) || intent.GetStringExtra("package") is not { } package ||
            intent.GetStringExtra("launch") is not { } launchId) return;
        var result = new WidgetHideResult(intent.GetLongExtra("serial", -1), package, launchId, intent.Action == Confirmed);
        var app = context.ApplicationContext ?? context;
        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                await AppWidgetCatalog.UpdateAsync(app, hide: result).ConfigureAwait(false);
            }
            finally { pending?.Finish(); }
        });
    }
}
