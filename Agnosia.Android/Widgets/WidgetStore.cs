using System.Text.Json;
using Agnosia.Android.Serialization;
using Agnosia.Models;
using Android.Appwidget;
using Android.Content;

namespace Agnosia.Android.Widgets;

internal sealed class WidgetStore(Context context)
{
    private const string SnapshotKey = "catalog";
    private readonly ISharedPreferences _preferences =
        context.GetSharedPreferences("agnosia_apps_widget", FileCreationMode.Private)!;

    internal static ComponentName Component(Context context, WidgetKind kind) =>
        new(context, Java.Lang.Class.FromType(kind switch
        {
            WidgetKind.Single => typeof(SingleAppWidgetProvider),
            WidgetKind.FreezeAll => typeof(FreezeAllWidgetProvider),
            _ => typeof(AppsWidgetProvider)
        }));

    internal static Dictionary<int, WidgetKind> Instances(Context context, AppWidgetManager manager)
    {
        var instances = new Dictionary<int, WidgetKind>();
        foreach (var kind in Enum.GetValues<WidgetKind>())
        {
            using var component = Component(context, kind);
            foreach (var id in manager.GetAppWidgetIds(component) ?? []) instances[id] = kind;
        }
        return instances;
    }

    internal WidgetSnapshot? ReadSnapshot()
    {
        if (_preferences.GetString(SnapshotKey, null) is not { } json) return null;
        try
        {
            var snapshot = JsonSerializer.Deserialize(json, AndroidStorageJsonContext.Default.WidgetSnapshot);
            return snapshot is { ProfileSerial: >= 0, Apps: not null } ? snapshot : null;
        }
        catch (JsonException) { return null; }
    }

    internal void WriteSnapshot(WidgetSnapshot snapshot) =>
        _preferences.Edit()!.PutString(SnapshotKey, JsonSerializer.Serialize(snapshot,
            AndroidStorageJsonContext.Default.WidgetSnapshot))!.Apply();

    internal WidgetSettings ReadSettings(int id, WidgetKind kind)
    {
        if (_preferences.GetString($"settings_{id}", null) is { } json)
        {
            try
            {
                if (JsonSerializer.Deserialize(json, AndroidStorageJsonContext.Default.WidgetSettings) is { Packages: not null } settings)
                    return settings;
            }
            catch (JsonException) { }
        }
        return kind == WidgetKind.Single
            ? WidgetSettings.Default with { Content = WidgetContent.Selected, AutoAdd = false,
                Background = WidgetBackground.Transparent, ShowLabels = false, IconSize = WidgetIconSize.Large }
            : WidgetSettings.Default;
    }

    internal void Save(int id, WidgetSettings settings)
    {
        var edit = _preferences.Edit()!;
        edit.PutString($"settings_{id}", JsonSerializer.Serialize(settings, AndroidStorageJsonContext.Default.WidgetSettings));
        ClearPage(edit, id);
        edit.Apply();
    }

    internal int PageStart(int id) => _preferences.GetInt($"start_{id}", 0);
    internal void SetPageStart(int id, int start) => _preferences.Edit()!.PutInt($"start_{id}", start)!.Apply();

    private static void ClearPage(ISharedPreferencesEditor edit, int id)
    {
        edit.Remove($"start_{id}");
        edit.Remove($"page_{id}"); // An earlier grid stored a page number, not an app offset.
    }

    internal void Remove(int[] ids)
    {
        var edit = _preferences.Edit()!;
        foreach (var id in ids)
        {
            edit.Remove($"settings_{id}");
            ClearPage(edit, id);
        }
        edit.Apply();
    }

    internal void Restore(int[] oldIds, int[] newIds)
    {
        if (oldIds.Length != newIds.Length) return;
        var edit = _preferences.Edit()!;
        foreach (var oldId in oldIds)
        {
            edit.Remove($"settings_{oldId}");
            ClearPage(edit, oldId);
        }
        for (var i = 0; i < newIds.Length; i++)
            if (_preferences.GetString($"settings_{oldIds[i]}", null) is { } settings)
                edit.PutString($"settings_{newIds[i]}", settings);
        edit.Apply();
    }

    internal void Clear(WidgetSnapshot? previous)
    {
        _preferences.Edit()!.Clear()!.Apply();
        if (previous is null) return;
        foreach (var app in previous.Apps) WidgetIconStore.Remove(context, previous.ProfileSerial, app);
    }
}
