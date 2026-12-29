using Agnosia.Models;
using Android.Appwidget;
using Android.Content;
using Android.Graphics;
using Android.Util;
using Android.Views;
using Android.Widget;
using Drawable = _Microsoft.Android.Resource.Designer.ResourceConstant.Drawable;
using Id = _Microsoft.Android.Resource.Designer.ResourceConstant.Id;
using Layout = _Microsoft.Android.Resource.Designer.ResourceConstant.Layout;

namespace Agnosia.Android.Widgets;

internal sealed class WidgetRenderer(Context context, int id, WidgetKind kind, WidgetSettings settings,
    WidgetSnapshot? snapshot, long serial, int start, bool paused, HashSet<string> visible)
{
    private readonly Dictionary<string, Bitmap?> _icons = new(StringComparer.Ordinal);
    private readonly WidgetApp[] _apps = snapshot?.Select(kind, settings) ?? [];

    internal static WidgetSize Measure(Context context, AppWidgetManager manager, int id)
    {
        using var options = manager.GetAppWidgetOptions(id);
        var landscape = context.Resources?.Configuration?.Orientation == global::Android.Content.Res.Orientation.Landscape;
        return Measure(options, landscape);
    }

    private static WidgetSize Measure(global::Android.OS.Bundle? options, bool landscape)
    {
        var width = options?.GetInt(landscape ? AppWidgetManager.OptionAppwidgetMaxWidth : AppWidgetManager.OptionAppwidgetMinWidth, 220) ?? 220;
        var height = options?.GetInt(landscape ? AppWidgetManager.OptionAppwidgetMinHeight : AppWidgetManager.OptionAppwidgetMaxHeight, 76) ?? 76;
        return new WidgetSize(width, height);
    }

    internal void Render(AppWidgetManager manager, WidgetSnapshot? priorStatuses = null)
    {
        if (priorStatuses is not null && kind == WidgetKind.FreezeAll) return;
        using var options = manager.GetAppWidgetOptions(id);
        var portrait = Measure(options, false);
        var landscape = Measure(options, true);
        if (priorStatuses is not null)
        {
            var before = priorStatuses.Select(kind, settings);
            if (!WidgetGrid.PageChanged(portrait, start, before, _apps)
                && (portrait == landscape || !WidgetGrid.PageChanged(landscape, start, before, _apps))) return;
        }
        try
        {
            // Rotation need not trigger OnAppWidgetOptionsChanged. Supply both
            // layouts to the host, sharing decoded icons across them.
            using var upright = Build(portrait);
            if (portrait == landscape || serial < 0 || kind != WidgetKind.FreezeAll && _apps.Length == 0)
            {
                manager.UpdateAppWidget(id, upright);
                return;
            }
            using var sideways = Build(landscape);
            using var responsive = new RemoteViews(sideways, upright);
            manager.UpdateAppWidget(id, responsive);
        }
        finally
        {
            foreach (var icon in _icons.Values) icon?.Dispose();
        }
    }

    private RemoteViews Build(WidgetSize size)
    {
        var view = new RemoteViews(context.PackageName, Layout.apps_widget);
        view.RemoveAllViews(Id.widget_apps);
        var light = settings.Background == WidgetBackground.Light;
        var transparent = settings.Background == WidgetBackground.Transparent;
        var textColor = light ? Color.Rgb(28, 34, 43) : Color.Rgb(245, 246, 248);
        view.SetImageViewResource(Id.widget_surface, light ? Drawable.widget_surface_light : Drawable.widget_surface);
        view.SetInt(Id.widget_surface, "setImageAlpha", transparent ? 0 : 255 * (100 - settings.Transparency) / 100);

        var freeze = kind == WidgetKind.FreezeAll;
        if (serial < 0 || !freeze && _apps.Length == 0)
        {
            var message = serial < 0 ? "Открыть Agnosia" : paused ? "Профиль на паузе" :
                kind == WidgetKind.Single ? "＋\nВыбрать" : snapshot is null ? "Обновить в Agnosia" :
                settings.Content == WidgetContent.Isolated ? "Нет изолированных приложений" : "Выбрать приложения";
            view.SetViewVisibility(Id.widget_apps, ViewStates.Gone);
            view.SetViewVisibility(Id.widget_message, ViewStates.Visible);
            view.SetTextColor(Id.widget_message, textColor);
            view.SetTextViewText(Id.widget_message, message);
            view.SetOnClickPendingIntent(Id.widget_message, WidgetLaunchActivity.CreatePendingIntent(context, id, serial));
            return view;
        }

        var grid = WidgetGrid.Fit(size.Width, size.Height, freeze ? 1 : _apps.Length, start);
        var cellCount = grid.NextCell >= 0 ? grid.NextCell + 1 : grid.Count;
        var rows = (cellCount + grid.Columns - 1) / grid.Columns;
        var cellHeight = size.Height / rows;
        var labels = settings.ShowLabels && cellHeight >= 60;
        var desiredSize = settings.IconSize switch { WidgetIconSize.Small => 38, WidgetIconSize.Large => 56, _ => 48 };
        var iconSize = Math.Max(24, Math.Min(desiredSize, Math.Min(
            (size.Width - 8) / grid.Columns - 4, cellHeight - (labels ? 17 : 2))));
        view.SetViewVisibility(Id.widget_apps, ViewStates.Visible);
        view.SetViewVisibility(Id.widget_message, ViewStates.Gone);
        for (var offset = 0; offset < cellCount; offset += grid.Columns)
        {
            var row = new RemoteViews(context.PackageName, Layout.widget_row);
            row.RemoveAllViews(Id.widget_row);
            for (var column = 0; column < grid.Columns; column++)
            {
                var index = offset + column;
                var cell = new RemoteViews(context.PackageName, Layout.widget_app);
                // A launcher can reuse this position after paging or resizing. Reset
                // optional content even when it was enabled for the previous app.
                cell.SetViewVisibility(Id.widget_cell, ViewStates.Visible);
                cell.SetViewVisibility(Id.widget_initial, ViewStates.Gone);
                cell.SetViewVisibility(Id.widget_badge, ViewStates.Gone);
                if (freeze)
                {
                    cell.SetImageViewResource(Id.widget_icon, WidgetActionGate.Shared.Freezing ? Drawable.widget_pending : Drawable.widget_freeze_all);
                    cell.SetTextViewTextSize(Id.widget_label, (int)ComplexUnitType.Sp, 9f);
                    cell.SetTextViewText(Id.widget_label, "Заморозить");
                    cell.SetContentDescription(Id.widget_cell, paused ? "Рабочий профиль на паузе" : "Заморозить все изолированные приложения");
                    cell.SetOnClickPendingIntent(Id.widget_cell, WidgetLaunchActivity.CreatePendingIntent(context, id, serial));
                }
                else if (index < grid.Count)
                {
                    var app = _apps[grid.Start + index];
                    visible.Add(app.PackageName);
                    BindApp(cell, app);
                }
                else if (index == grid.NextCell)
                {
                    cell.SetImageViewResource(Id.widget_icon, Drawable.widget_next);
                    cell.SetTextViewText(Id.widget_label, "Далее");
                    cell.SetContentDescription(Id.widget_cell, "Следующая страница");
                    cell.SetOnClickPendingIntent(Id.widget_cell, AppsWidgetProvider.ChangePage(context, id, grid.NextStart));
                }
                else cell.SetViewVisibility(Id.widget_cell, ViewStates.Invisible);

                cell.SetViewLayoutWidth(Id.widget_icon_frame, iconSize, (int)ComplexUnitType.Dip);
                cell.SetViewLayoutHeight(Id.widget_icon_frame, iconSize, (int)ComplexUnitType.Dip);
                cell.SetViewVisibility(Id.widget_label, labels ? ViewStates.Visible : ViewStates.Gone);
                cell.SetTextColor(Id.widget_label, textColor);
                cell.SetTextColor(Id.widget_initial, textColor);
                cell.SetInt(Id.widget_icon, "setImageAlpha", paused ? 95 : 255);
                row.AddStableView(Id.widget_row, cell, column);
            }
            view.AddStableView(Id.widget_apps, row, offset / grid.Columns);
        }
        return view;
    }

    private void BindApp(RemoteViews cell, WidgetApp app)
    {
        if (!_icons.TryGetValue(app.PackageName, out var bitmap))
        {
            var bytes = WidgetIconStore.Read(context, serial, app);
            _icons[app.PackageName] = bitmap = bytes is null ? null : BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length);
        }
        if (bitmap is not null)
            cell.SetImageViewBitmap(Id.widget_icon, bitmap);
        else
        {
            cell.SetImageViewResource(Id.widget_icon, 0);
            cell.SetViewVisibility(Id.widget_initial, ViewStates.Visible);
            cell.SetTextViewText(Id.widget_initial,
                System.Globalization.StringInfo.GetNextTextElement(app.Label).ToUpperInvariant());
        }

        var pending = WidgetActionGate.Shared.IsPending(app);
        var (badge, state) = paused ? (Drawable.widget_paused, "Рабочий профиль на паузе") :
            pending ? (Drawable.widget_pending, "Выполняется операция") : app.Status switch
            {
                WidgetStatus.Frozen => (Drawable.widget_frozen, "Заморожено"),
                WidgetStatus.Isolated => (Drawable.widget_isolated, "Изолировано"),
                WidgetStatus.Pending => (Drawable.widget_pending, "Ожидание заморозки"),
                WidgetStatus.HideFailed => (Drawable.widget_failed, "Не удалось заморозить. Открыть управление"),
                _ => (Drawable.widget_android, "Управляется Android")
            };
        if (settings.ShowStatus || paused || app.Status == WidgetStatus.HideFailed)
        {
            cell.SetViewVisibility(Id.widget_badge, ViewStates.Visible);
            cell.SetImageViewResource(Id.widget_badge, badge);
        }
        cell.SetTextViewText(Id.widget_label, app.Label);
        cell.SetContentDescription(Id.widget_cell, $"{app.Label}. {state}");
        cell.SetOnClickPendingIntent(Id.widget_cell,
            WidgetLaunchActivity.CreatePendingIntent(context, id, serial, app.PackageName));
    }
}
