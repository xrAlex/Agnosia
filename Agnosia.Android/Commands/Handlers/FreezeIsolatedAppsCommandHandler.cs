#if AGNOSIA_ANDROID
using System.Diagnostics;
using System.Text.Json;
using Agnosia.Android.Services;
#endif

namespace Agnosia.Android.Commands.Handlers;

internal sealed record WidgetFreezeOutcome(string PackageName, string? LaunchId, bool Hidden);
internal sealed record FreezeIsolatedAppsResult(int Requested, int Failed, WidgetFreezeOutcome[] Outcomes);

internal sealed class FreezeIsolatedAppsCommandHandler : IAndroidCommandHandler
{
    public AndroidCommandKind Kind => AndroidCommandKind.FreezeIsolatedApps;

#if AGNOSIA_ANDROID
    public async Task<AndroidCommandResultEnvelope> ExecuteAsync(AndroidCommandEnvelope envelope,
        AndroidCommandExecutionContext context, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        AndroidCommandResultEnvelope Failure(string message, string code) =>
            AndroidCommandResultEnvelope.Failure(envelope.CorrelationId, envelope.Kind, context.Transport,
                message, code, stopwatch.Elapsed, "widget freeze");

        if (!IsEmptyRequest(envelope.PayloadJson))
            return Failure("Freeze all does not accept parameters.", "invalid_request");

        using var operation = await HiddenAppSessionConcurrency.EnterOperationAsync(cancellationToken).ConfigureAwait(false);
        if (global::Android.OS.Looper.MainLooper?.IsCurrentThread == true)
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        cancellationToken.ThrowIfCancellationRequested();
        if (context.ActualProfile != AndroidCommandExecutionProfile.Work || context.PolicyManager is null
            || context.Admin is null || context.Context.PackageName is not { } self
            || !context.PolicyManager.IsProfileOwnerApp(self))
            return Failure("Work profile owner required.", "profile_owner_required");
        if (context.Context.PackageManager is null)
            return Failure("Work app inventory is unavailable.", AndroidCommandContract.ErrorAppInventoryUnavailable);

        // Once completion begins, finish persisting and scheduling recovery even if
        // the caller stops waiting for the result.
        var result = HiddenAppSessionMonitorService.FreezeWidgetSessionsUnderGate(context.Context);
        var payload = JsonSerializer.Serialize(result, CommandJsonContext.Default.FreezeIsolatedAppsResult);
        return AndroidCommandResultEnvelope.Success(envelope.CorrelationId, envelope.Kind, context.Transport,
            payload, "Isolated app freeze requested.", stopwatch.Elapsed, "widget freeze");
    }
#endif

    internal static bool IsEmptyRequest(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return true;
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(payload);
            return json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Null
                   || (json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                       && !json.RootElement.EnumerateObject().Any());
        }
        catch (System.Text.Json.JsonException) { return false; }
    }
}
