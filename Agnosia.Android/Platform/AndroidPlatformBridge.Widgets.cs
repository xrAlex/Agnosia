using Agnosia.Android.Widgets;
using Agnosia.Models;
using Android.Appwidget;

namespace Agnosia.Android.Platform;

public sealed partial class AndroidPlatformBridge
{
    // Only our private widget activity can request this navigation. The exported
    // launcher activity does not accept widget IDs or package names from intents.
    private WidgetNavigation? _pendingNavigation;
    internal bool HasWidgetNavigation => Volatile.Read(ref _pendingNavigation) is not null;
    internal void QueueWidgetNavigation(WidgetNavigation request) => Interlocked.Exchange(ref _pendingNavigation, request);
    public WidgetNavigation? TakeWidgetNavigation() => Interlocked.Exchange(ref _pendingNavigation, null);

    public Task<WidgetEditorSnapshot> LoadWidgetEditorAsync(CancellationToken cancellationToken = default)
    {
        var context = global::Android.App.Application.Context;
        return Task.Run(async () =>
        {
            if (AppWidgetManager.GetInstance(context) is not { } manager || AgnosiaUtilities.IsProfileOwner(context))
                return new WidgetEditorSnapshot([], [], false, false);
            var instances = WidgetStore.Instances(context, manager);
            if (instances.Count != 0)
                await AppWidgetCatalog.UpdateAsync(context, WidgetRefresh.OpenEditor).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var profile = WidgetProfile.Read(context);
            var store = new WidgetStore(context);
            var snapshot = store.ReadSnapshot();
            if (snapshot?.ProfileSerial != profile.Serial) snapshot = null;
            var apps = snapshot?.Apps ?? [];
            var widgets = instances.Select(pair =>
            {
                var (id, kind) = pair;
                var size = WidgetRenderer.Measure(context, manager, id);
                var title = kind switch
                {
                    WidgetKind.Single => "Одно приложение · 1×1",
                    WidgetKind.FreezeAll => "Заморозить всё · 1×1",
                    _ => $"Приложения · {size.Columns}×{size.Rows}"
                };
                return new WidgetInstance(id, kind, title, store.ReadSettings(id, kind));
            }).ToArray();
            var choices = apps.Select(app => new WidgetAppChoice(app.PackageName, app.Label, app.IsIsolated)).ToArray();
            return new WidgetEditorSnapshot(widgets, choices, manager.IsRequestPinAppWidgetSupported,
                profile.Serial >= 0 && !profile.Paused, profile.Serial, snapshot?.Complete == true && !profile.Paused);
        }, cancellationToken);
    }

    public Task<OperationResult> SaveWidgetSettingsAsync(int widgetId, long profileSerial, WidgetSettings settings,
        CancellationToken cancellationToken = default) => Task.Run(
        () => AppWidgetCatalog.SaveAsync(global::Android.App.Application.Context, widgetId, profileSerial, settings, cancellationToken),
        cancellationToken);

    public Task<OperationResult> RequestWidgetAsync(WidgetKind kind, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var activity = _activityHostAccessor.GetInitializedActivity();
        if (!Enum.IsDefined(kind) || AppWidgetManager.GetInstance(activity) is not { } manager
            || !manager.IsRequestPinAppWidgetSupported || AgnosiaUtilities.IsProfileOwner(activity))
            return Task.FromResult(OperationResult.Failure("Добавьте виджет через меню главного экрана Android."));

        using var component = WidgetStore.Component(activity, kind);
        return Task.FromResult(manager.RequestPinAppWidget(component, null, null)
            ? OperationResult.Success("Подтвердите добавление на главном экране.")
            : OperationResult.Failure("Лаунчер не принял запрос. Добавьте виджет через меню главного экрана."));
    }
}
