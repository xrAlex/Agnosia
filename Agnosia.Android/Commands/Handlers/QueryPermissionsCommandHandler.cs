using System.Text.Json.Serialization;
using Agnosia.Android.Api.Commands;
#if AGNOSIA_ANDROID
using System.Diagnostics;
using System.Text.Json;
#endif

namespace Agnosia.Android.Commands.Handlers;

internal sealed class QueryPermissionsCommandHandler(AndroidCommandKind kind = AndroidCommandKind.QueryPermissions) : IAndroidCommandHandler
{
    public AndroidCommandKind Kind => kind;

#if AGNOSIA_ANDROID
    public Task<AndroidCommandResultEnvelope> ExecuteAsync(
        AndroidCommandEnvelope envelope,
        AndroidCommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var stopwatch = Stopwatch.StartNew();
        var usageStatsAccess = AndroidUsageStatsAccessApi.HasAccess(
            context.Context,
            "AgnosiaCommandPermissions");
        var packageInstallAccess = AndroidPackageApi.CanRequestInstalls(
            context.Context,
            "AgnosiaCommandPermissions");
        var allFilesAccess = AndroidPermissionApi.HasAllFilesAccess(context.Context);
        var payloadJson = JsonSerializer.Serialize(new QueryPermissionsPayload(
            usageStatsAccess,
            packageInstallAccess,
            allFilesAccess), CommandJsonContext.Default.QueryPermissionsPayload);

        stopwatch.Stop();
        return Task.FromResult(AndroidCommandResultEnvelope.Success(
            envelope.CorrelationId,
            envelope.Kind,
            context.Transport,
            payloadJson,
            "Permission access query completed.",
            stopwatch.Elapsed,
            $"usageStatsAccess={usageStatsAccess}; packageInstallAccess={packageInstallAccess}; allFilesAccess={allFilesAccess}"));
    }
#endif
}

internal sealed record QueryPermissionsPayload(
    [property: JsonPropertyName(AndroidCommandContract.ResultUsageStatsAccess)] bool UsageStatsAccess,
    [property: JsonPropertyName(AndroidCommandContract.ResultPackageInstallAccess)] bool PackageInstallAccess,
    [property: JsonPropertyName(AndroidCommandContract.ResultAllFilesAccess)] bool AllFilesAccess);
