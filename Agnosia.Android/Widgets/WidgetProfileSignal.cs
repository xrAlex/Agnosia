using Agnosia.Android.Infrastructure;
using Android.Content;
using Android.OS;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Widgets;

// The parent may no longer have a process when Android stops the work profile.
// Give the work process a way to request a recheck, never permission to set a status.
internal sealed class WidgetProfileSignal : BroadcastReceiver
{
    internal const string Changed = "com.agnosia.app.WIDGET_PROFILE_CHANGED";
    private const string Callback = AndroidCommandContract.ExtraWidgetProfileCallback;
    private static readonly Lock Sync = new();
    private static WidgetProfileSignal? _receiver;
    private static PendingIntent? _parent;
    private static long _serial = -1;
    private PendingIntent? _signal;

    // Called under the catalog update gate in the personal profile.
    internal static void Track(Context context, long serial, long previousSerial)
    {
        try
        {
            lock (Sync)
            {
                // The last widget can disappear before its first catalog read succeeds.
                if (serial < 0 && previousSerial < 0) previousSerial = WidgetProfile.StoredSerial;
                if (previousSerial >= 0 && previousSerial != serial && previousSerial != _serial)
                    GetSignal(context, previousSerial, PendingIntentFlags.NoCreate)?.Cancel();
                if (_serial == serial) return;
                _parent?.Cancel();
                _parent = serial < 0 ? null : GetSignal(context, serial, PendingIntentFlags.UpdateCurrent);
                _serial = _parent is null ? -1 : serial;
            }
        }
        catch (Exception ex) { Log.Warn("AgnosiaWidget", $"Profile callback unavailable: {ex.GetType().Name}."); }
    }

    private static PendingIntent? GetSignal(Context context, long serial, PendingIntentFlags flags)
    {
        using var intent = new Intent(context, typeof(AppsWidgetProvider));
        intent.SetAction(Changed);
        intent.SetData(global::Android.Net.Uri.Parse($"agnosia-widget://profile/{serial}"));
        intent.PutExtra("serial", serial);
        return PendingIntent.GetBroadcast(context, 0, intent, flags | PendingIntentFlags.Immutable);
    }

    internal static void Attach(Bundle bundle)
    {
        lock (Sync)
            if (_parent is not null) bundle.PutParcelable(Callback, _parent);
    }

    internal static void Attach(Intent intent, Context? context = null, long serial = -1)
    {
        lock (Sync)
        {
            // A launch may race the first catalog redraw after a cold start.
            var callback = context is not null && serial >= 0 && _serial != serial
                ? GetSignal(context, serial, PendingIntentFlags.UpdateCurrent) : _parent;
            if (callback is not null) intent.PutExtra(Callback, callback);
        }
    }

    internal static bool IsFromParent(Context context, PendingIntent callback) =>
        callback is { IsImmutable: true, IsBroadcast: true } && callback.CreatorPackage == context.PackageName &&
        ProviderCallerIdentity.IsSameApp(callback.CreatorUid, Process.MyUid()) &&
        ProviderProfileIdentity.IsSibling(context, ProviderProfileIdentity.UserId(callback.CreatorUserHandle));

    // Only called after verifying the signed provider or Activity request.
    internal static void Register(Context context, Bundle? bundle, int? callerUid = null, WidgetHideCallbacks? launch = null)
    {
        try
        {
            var callback = AndroidIntentExtras.ReadPendingIntent(bundle, Callback);
            if (callback is null || (callerUid.HasValue && callback.CreatorUid != callerUid) || !IsFromParent(context, callback))
                return;
            Listen(context, callback, launch: launch);
        }
        catch (Exception ex) { Log.Warn("AgnosiaWidget", $"Profile listener unavailable: {ex.GetType().Name}."); }
    }

    // A restarted work service can deliver a stored hide result without another
    // catalog query. Reattach the lost receivers without replacing the job.
    internal static void Restore(Context context)
    {
        try
        {
            lock (Sync)
            {
                if (_receiver is not null) return;
                var callback = WidgetRefreshJob.GetProfileCallback(context);
                if (callback is not null && IsFromParent(context, callback))
                    GetReceiver(context)._signal = callback;
            }
        }
        catch (Exception ex) { Log.Warn("AgnosiaWidget", $"Cannot restore widget listener: {ex.GetType().Name}."); }
    }

    private static WidgetProfileSignal GetReceiver(Context context)
    {
        if (_receiver is not null) return _receiver;
        var receiver = new WidgetProfileSignal();
        var app = context.ApplicationContext ?? context;
        void Subscribe(IntentFilter filter)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                app.RegisterReceiver(receiver, filter, ReceiverFlags.NotExported);
            else
                app.RegisterReceiver(receiver, filter);
        }

        using var shutdown = new IntentFilter(Intent.ActionShutdown);
        Subscribe(shutdown);
        if (ProviderTransportOptions.Enabled)
        {
            // Full removal excludes DPM hides. Replacement also reports PACKAGE_ADDED.
            using var packages = new IntentFilter(Intent.ActionPackageAdded);
            packages.AddAction(Intent.ActionPackageFullyRemoved);
            packages.AddDataScheme("package");
            try { Subscribe(packages); }
            catch
            {
                app.UnregisterReceiver(receiver);
                throw;
            }
        }
        return _receiver = receiver;
    }

    internal static bool Listen(Context context, PendingIntent callback, bool renew = false, WidgetHideCallbacks? launch = null)
    {
        lock (Sync)
        {
            var receiver = GetReceiver(context);
            if (renew && receiver._signal is not null && !callback.Equals(receiver._signal)) return false;
            receiver._signal = callback;
            if (WidgetRefreshJob.Listen(context, callback, launch, renew)) return true;
            Log.Warn("AgnosiaWidget", "Android rejected the widget event listener.");
            return false;
        }
    }

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent?.Action != Intent.ActionShutdown &&
            (intent?.Action is not (Intent.ActionPackageAdded or Intent.ActionPackageFullyRemoved) ||
             intent.Data?.SchemeSpecificPart == context?.PackageName)) return;
        PendingIntent? callback;
        lock (Sync) callback = _signal;
        try { callback?.Send(); }
        catch (PendingIntent.CanceledException)
        {
            if (context is not null && callback is not null) Forget(context, callback);
        }
        catch (Exception ex) { Log.Warn("AgnosiaWidget", $"Profile callback failed: {ex.GetType().Name}."); }
    }

    private static void Forget(Context context, PendingIntent callback)
    {
        try
        {
            lock (Sync)
            {
                if (_receiver is null || !callback.Equals(_receiver._signal)) return;
                (context.ApplicationContext ?? context).UnregisterReceiver(_receiver);
                _receiver = null;
                WidgetRefreshJob.Cancel(context);
            }
        }
        catch (Exception ex) { Log.Warn("AgnosiaWidget", $"Cannot detach widget listener: {ex.GetType().Name}."); }
    }
}
