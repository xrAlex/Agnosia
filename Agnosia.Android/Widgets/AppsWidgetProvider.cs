using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.OS;

namespace Agnosia.Android.Widgets;

[BroadcastReceiver(Name = "com.agnosia.app.AppsWidgetProvider", Exported = false, Label = "@string/widget_apps_title")]
[IntentFilter(["android.appwidget.action.APPWIDGET_UPDATE"])]
[MetaData("android.appwidget.provider", Resource = "@xml/apps_widget")]
public sealed class AppsWidgetProvider : AgnosiaWidgetProvider
{
    private const string PageAction = "com.agnosia.app.WIDGET_PAGE";
    private const string PackagesChangedAction = "com.agnosia.app.WIDGET_PACKAGES_CHANGED";

    internal static void RequestPackageRefresh(Context context)
    {
        using var signal = new Intent(context, typeof(AppsWidgetProvider));
        signal.SetAction(PackagesChangedAction);
        context.SendBroadcast(signal);
    }

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null) return;
        if (intent.Action == WidgetProfileSignal.Changed)
        {
            var serial = intent.GetLongExtra("serial", -1);
            if (serial >= 0 && serial == WidgetProfile.StoredSerial)
                RunPending(context, app => AppWidgetCatalog.UpdateAsync(app, WidgetRefresh.WorkSignal, dashboard: new(serial)));
            return;
        }
        if (intent.Action == PackagesChangedAction)
        {
            RunPending(context, WidgetPackageObserver.RefreshPendingAsync);
            return;
        }
        if (intent.Action == PageAction)
        {
            var id = intent.GetIntExtra("widgetId", -1);
            var start = intent.GetIntExtra("start", 0);
            Update(context, WidgetRefresh.Interaction, id, start);
            return;
        }

        base.OnReceive(context, intent);
    }

    internal static PendingIntent? ChangePage(Context context, int widgetId, int start)
    {
        var intent = new Intent(context, typeof(AppsWidgetProvider));
        intent.SetAction(PageAction);
        // Extras do not identify a PendingIntent. Keep each destination stable
        // while the launcher switches page or orientation.
        intent.SetData(global::Android.Net.Uri.Parse($"agnosia-widget://page/{widgetId}/{start}"));
        intent.PutExtra("widgetId", widgetId);
        intent.PutExtra("start", start);
        return PendingIntent.GetBroadcast(context, widgetId, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
    }
}

[BroadcastReceiver(Name = "com.agnosia.app.SingleAppWidgetProvider", Exported = false, Label = "@string/widget_single_title")]
[IntentFilter(["android.appwidget.action.APPWIDGET_UPDATE"])]
[MetaData("android.appwidget.provider", Resource = "@xml/single_app_widget")]
public sealed class SingleAppWidgetProvider : AgnosiaWidgetProvider;

[BroadcastReceiver(Name = "com.agnosia.app.FreezeAllWidgetProvider", Exported = false, Label = "@string/widget_freeze_title")]
[IntentFilter(["android.appwidget.action.APPWIDGET_UPDATE"])]
[MetaData("android.appwidget.provider", Resource = "@xml/freeze_all_widget")]
public sealed class FreezeAllWidgetProvider : AgnosiaWidgetProvider;

public abstract class AgnosiaWidgetProvider : AppWidgetProvider
{
    public override void OnUpdate(Context? context, AppWidgetManager? manager, int[]? ids)
    {
        if (context is not null) Update(context, WidgetRefresh.IfStale);
    }

    public override void OnAppWidgetOptionsChanged(Context? context, AppWidgetManager? manager, int id, Bundle? options)
    {
        if (context is not null) Update(context, WidgetRefresh.Interaction, id);
    }

    public override void OnDeleted(Context? context, int[]? ids)
    {
        if (context is not null && ids is not null) new WidgetStore(context).Remove(ids);
    }

    public override void OnRestored(Context? context, int[]? oldWidgetIds, int[]? newWidgetIds)
    {
        if (context is not null && oldWidgetIds is not null && newWidgetIds is not null)
            new WidgetStore(context).Restore(oldWidgetIds, newWidgetIds);
    }

    public override void OnDisabled(Context? context)
    {
        if (context is not null) Update(context, WidgetRefresh.Cached);
    }

    private protected void Update(Context context, WidgetRefresh mode, int widgetId = -1, int? start = null) =>
        RunPending(context, app => AppWidgetCatalog.UpdateAsync(app, mode, widgetId, start));

    private protected void RunPending(Context context, Func<Context, Task> update)
    {
        var pending = GoAsync();
        var app = context.ApplicationContext ?? context;
        _ = Task.Run(async () =>
        {
            try { await update(app).ConfigureAwait(false); }
            finally { pending?.Finish(); }
        });
    }

}
