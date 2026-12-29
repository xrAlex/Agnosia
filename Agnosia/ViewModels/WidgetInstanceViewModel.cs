using Agnosia.Models;

namespace Agnosia.ViewModels;

public sealed class WidgetInstanceViewModel(WidgetInstance instance, IEnumerable<WidgetAppChoice> apps)
{
    public WidgetInstance Instance { get; } = instance;
    public int Id => Instance.Id;
    public WidgetKind Kind => Instance.Kind;
    public string Description { get; } = BuildDescription(instance, apps);

    private static string BuildDescription(WidgetInstance instance, IEnumerable<WidgetAppChoice> apps)
    {
        if (instance.Kind == WidgetKind.Single && instance.Settings.Packages is [var package] &&
            apps.FirstOrDefault(a => a.PackageName == package) is { } app)
            return $"{app.Label} · 1×1 · №{instance.Id}";
        return $"{instance.Title} · №{instance.Id}";
    }
}
