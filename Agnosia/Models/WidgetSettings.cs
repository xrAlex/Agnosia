namespace Agnosia.Models;

public enum WidgetKind { Apps, Single, FreezeAll }
public enum WidgetContent { All, Isolated, Selected }
public enum WidgetOrder { Alphabetical, Manual }
public enum WidgetBackground { Dark, Light, Transparent }
public enum WidgetIconSize { Small, Normal, Large }

public sealed record WidgetSettings(
    WidgetContent Content,
    WidgetOrder Order,
    WidgetBackground Background,
    int Transparency,
    bool ShowLabels,
    bool ShowStatus,
    WidgetIconSize IconSize,
    bool AutoAdd,
    string[] Packages)
{
    public static WidgetSettings Default { get; } = new(WidgetContent.All, WidgetOrder.Alphabetical,
        WidgetBackground.Dark, 8, true, true, WidgetIconSize.Normal, true, []);
}

public sealed record WidgetInstance(int Id, WidgetKind Kind, string Title, WidgetSettings Settings);

public sealed record WidgetNavigation(int WidgetId, string? FailedPackage = null);

public sealed record WidgetAppChoice(string PackageName, string Label, bool IsIsolated);

public sealed record WidgetEditorSnapshot(
    WidgetInstance[] Widgets, WidgetAppChoice[] Apps, bool CanPin, bool ProfileAvailable,
    long ProfileSerial = -1, bool CatalogComplete = false);
