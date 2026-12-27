using System.Text.Json.Serialization;
using Agnosia.Android.Api.Commands;
#if AGNOSIA_ANDROID
using System.Diagnostics;
using System.Text.Json;
using Agnosia.Android.Services;
#endif

namespace Agnosia.Android.Commands.Handlers;

internal sealed record SetPackageHiddenRequest([property: JsonPropertyName(AndroidCommandContract.ExtraPackage)] string PackageName);

internal sealed class SetPackageHiddenCommandHandler(bool hidden) : IAndroidCommandHandler
{
    public AndroidCommandKind Kind => hidden ? AndroidCommandKind.FreezePackage : AndroidCommandKind.UnfreezePackage;

#if AGNOSIA_ANDROID
    public async Task<AndroidCommandResultEnvelope> ExecuteAsync(AndroidCommandEnvelope envelope,
        AndroidCommandExecutionContext context, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var request = JsonSerializer.Deserialize(envelope.PayloadJson ?? "null", CommandJsonContext.Default.SetPackageHiddenRequest);
        var package = request?.PackageName;
        if (context.ActualProfile != AndroidCommandExecutionProfile.Work || context.PolicyManager is null
            || context.Admin is null || string.IsNullOrWhiteSpace(package))
            return Failure("Не удалось определить приложение рабочего профиля.", "invalid_request");

        using (await HiddenAppSessionConcurrency.EnterOperationAsync(cancellationToken).ConfigureAwait(false))
        {
            // Activity commands can acquire the lease on the main thread. Let PackageManager
            // persist the change on a worker before reporting the result to the caller.
            if (global::Android.OS.Looper.MainLooper?.IsCurrentThread == true)
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            cancellationToken.ThrowIfCancellationRequested();
            if (hidden && AndroidWorkProfilePackageClassifier.IsSystemPackage(context.Context.PackageManager, package))
                return Success("Системные приложения рабочего профиля не замораживаются Agnosia.");

            const string tag = "AgnosiaPackageHidden";
            // Hiding a running package even briefly force-stops it. An explicit unfreeze
            // ends monitoring as soon as Android confirms the requested visibility.
            if (!AndroidPolicyApi.TrySetApplicationHidden(context.PolicyManager, context.Admin, package, hidden, tag, out var error))
                return Failure(error ?? "Не удалось изменить видимость приложения.", "package_policy_failed");
            HiddenAppSessionMonitorService.CompletePackage(context.Context, package, hidden);
            AndroidQueryCache.Shared.ClearAppInventoryQueries();
        }
        if (hidden) return Success("Приложение скрыто.");

        var keyboardId = await AndroidKeyboardApi.FindRestoredKeyboardAsync(context.Context, package, cancellationToken)
            .ConfigureAwait(false);
        return Success("Приложение снова доступно в рабочем профиле.",
            keyboardId is null ? null : JsonSerializer.Serialize(keyboardId, CommandJsonContext.Default.String));

        AndroidCommandResultEnvelope Success(string message, string? data = null) => AndroidCommandResultEnvelope.Success(
            envelope.CorrelationId, envelope.Kind, context.Transport, data, message, stopwatch.Elapsed, "desired-state; session-serialized");
        AndroidCommandResultEnvelope Failure(string message, string errorCode) => AndroidCommandResultEnvelope.Failure(envelope.CorrelationId,
            envelope.Kind, context.Transport, message, errorCode, stopwatch.Elapsed, "desired-state; session-serialized");
    }
#endif
}
