using Agnosia.Models;

namespace Agnosia.Platform;

public interface IDashboardPlatformService
{
    Task PrepareDashboardRefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    Task<DashboardSnapshot> LoadDashboardProfileAsync(CancellationToken cancellationToken = default);

    Task<DashboardAppInventorySnapshot> LoadAppInventoryAsync(
        DashboardSnapshot profileSnapshot,
        CancellationToken cancellationToken = default);

    Task<AppSnapshot?> LoadAppRiskAsync(
        AppSnapshot app,
        bool analyzeCode,
        CancellationToken cancellationToken = default) => Task.FromResult<AppSnapshot?>(null);

    // Background checks must never start an activity or ask for interaction.
    Task<AppSnapshot?> LoadBackgroundAppRiskAsync(AppSnapshot app, CancellationToken cancellationToken)
        => Task.FromResult<AppSnapshot?>(null);

    Task<IReadOnlyDictionary<AppItemKey, byte[]?>> LoadAppIconsAsync(
        IReadOnlyList<AppSnapshot> apps,
        CancellationToken cancellationToken = default);
}
