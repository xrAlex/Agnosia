using Agnosia.Models;

namespace Agnosia.Platform;

public interface ISettingsPlatformService
{
    void SetCommandTransportPreference(CommandTransportPreference preference);

    Task<OperationResult> SaveSettingsAsync(AppSettingsSnapshot settings,
        CancellationToken cancellationToken = default);

    // The dashboard edits preferences. Module activation has its own permission checks and persistence.
    Task<OperationResult> SaveDashboardSettingsAsync(AppSettingsSnapshot settings,
        CancellationToken cancellationToken = default) => SaveSettingsAsync(settings, cancellationToken);

    Task<OperationResult> OpenDocumentsUiAsync(CancellationToken cancellationToken = default);
}
