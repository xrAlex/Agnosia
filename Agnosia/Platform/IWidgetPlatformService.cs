using Agnosia.Models;

namespace Agnosia.Platform;

public interface IWidgetPlatformService
{
    WidgetNavigation? TakeWidgetNavigation() => null;

    Task<WidgetEditorSnapshot> LoadWidgetEditorAsync(CancellationToken cancellationToken = default);

    Task<OperationResult> SaveWidgetSettingsAsync(int widgetId, long profileSerial, WidgetSettings settings,
        CancellationToken cancellationToken = default);

    Task<OperationResult> RequestWidgetAsync(WidgetKind kind, CancellationToken cancellationToken = default);
}
