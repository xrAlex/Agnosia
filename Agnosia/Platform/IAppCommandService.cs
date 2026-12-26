using Agnosia.Models;

namespace Agnosia.Platform;

public interface IAppCommandService
{
    Task<OperationResult> InstallWorkApkAsync(CancellationToken cancellationToken = default);

    Task<OperationResult> CloneAsync(AppSnapshot app, CancellationToken cancellationToken = default);

    Task<OperationResult> CloneForMoveAsync(AppSnapshot app, CancellationToken cancellationToken = default)
        => CloneAsync(app, cancellationToken);

    Task<OperationResult> VerifyWorkCopyAsync(AppSnapshot app, CancellationToken cancellationToken = default);

    Task<OperationResult> UninstallAsync(AppSnapshot app, CancellationToken cancellationToken = default);

    Task<OperationResult> SetFrozenAsync(AppSnapshot app, bool hidden, CancellationToken cancellationToken = default);

    Task<OperationResult> ForceFreezeAsync(AppSnapshot app, CancellationToken cancellationToken = default);

    Task<OperationResult> CreateShortcutAsync(AppSnapshot app, CancellationToken cancellationToken = default);

    Task<OperationResult> LaunchAsync(AppSnapshot app, CancellationToken cancellationToken = default);

    Task<OperationResult> SetInteractionAccessAsync(AppSnapshot app, bool enabled,
        CancellationToken cancellationToken = default);

    Task<OperationResult> SetLockdownInternetAccessAsync(AppSnapshot app, bool blocked,
        CancellationToken cancellationToken = default);

    Task<OperationResult> RevokeRuntimePermissionsAsync(AppSnapshot app, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AppPermissionSnapshot>> LoadAppPermissionsAsync(AppSnapshot app,
        CancellationToken cancellationToken = default);

    Task<OperationResult> SetAppPermissionDeniedAsync(AppSnapshot app, string permission, bool denied,
        CancellationToken cancellationToken = default);

    Task<OperationResult> RevokeAppPermissionAsync(AppSnapshot app, string permission,
        CancellationToken cancellationToken = default);
}
