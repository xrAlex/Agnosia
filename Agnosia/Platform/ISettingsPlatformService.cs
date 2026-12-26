using Agnosia.Models;

namespace Agnosia.Platform;

public interface ISettingsPlatformService
{
    void SetCommandTransportPreference(CommandTransportPreference preference);

    Task<OperationResult> SaveSettingsAsync(AppSettingsSnapshot settings,
        CancellationToken cancellationToken = default);

    // The dashboard edits preferences. Module activation has its own permission checks and persistence.
    async Task<(bool SavedLocally, OperationResult Result)> SaveDashboardSettingsAsync(
        AppSettingsSnapshot settings, CancellationToken cancellationToken = default)
    {
        var result = await SaveSettingsAsync(settings, cancellationToken).ConfigureAwait(false);
        return (result.Succeeded, result);
    }

    Task<OperationResult> OpenDocumentsUiAsync(CancellationToken cancellationToken = default);

    Task<OperationResult> PinFileShuttleShortcutAsync(CancellationToken cancellationToken = default);
}
