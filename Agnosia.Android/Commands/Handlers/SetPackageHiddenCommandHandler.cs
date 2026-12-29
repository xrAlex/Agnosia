using System.Text.Json.Serialization;
using Agnosia.Android.Api.Commands;
#if AGNOSIA_ANDROID
using System.Diagnostics;
using System.Text.Json;
using Agnosia.Android.Services;
using Android.Content.PM;
#endif

namespace Agnosia.Android.Commands.Handlers;

internal sealed record SetPackageHiddenRequest(
    [property: JsonPropertyName(AndroidCommandContract.ExtraPackage)] string PackageName,
    [property: JsonPropertyName(AndroidCommandContract.ExtraAfterInstall), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool AfterInstall = false);

internal enum PackageVisibilityResult { Applied, Missing, Unavailable, SystemApp, Rejected }

internal sealed class SetPackageHiddenCommandHandler(bool hidden) : IAndroidCommandHandler
{
    public AndroidCommandKind Kind => hidden ? AndroidCommandKind.FreezePackage : AndroidCommandKind.UnfreezePackage;

    // A successful installer callback can precede policy readiness. Retry only
    // the new copy, inside the original work command, never an uncertain dispatch.
    internal async Task<PackageVisibilityResult> ApplyAsync(bool afterInstall, Func<PackageVisibilityResult> apply,
        Func<CancellationToken, Task> wait, CancellationToken token)
    {
        var retries = hidden && afterInstall ? 20 : 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var result = apply();
            if (result is PackageVisibilityResult.Applied or PackageVisibilityResult.SystemApp || retries-- == 0)
                return result;
            await wait(token).ConfigureAwait(false);
        }
    }

#if AGNOSIA_ANDROID
    public async Task<AndroidCommandResultEnvelope> ExecuteAsync(AndroidCommandEnvelope envelope,
        AndroidCommandExecutionContext context, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var request = JsonSerializer.Deserialize(envelope.PayloadJson ?? "null", CommandJsonContext.Default.SetPackageHiddenRequest);
        if (context.ActualProfile != AndroidCommandExecutionProfile.Work || context.PolicyManager is null
            || context.Admin is null || request is null || string.IsNullOrWhiteSpace(request.PackageName))
            return Failure("Не удалось определить приложение рабочего профиля.", "invalid_request");

        var package = request.PackageName;
        using (await HiddenAppSessionConcurrency.EnterOperationAsync(cancellationToken).ConfigureAwait(false))
        {
            // Activity commands can acquire the lease on the main thread. Let PackageManager
            // persist the change on a worker before reporting the result to the caller.
            if (global::Android.OS.Looper.MainLooper?.IsCurrentThread == true)
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            string? error = null;
            PackageVisibilityResult Apply()
            {
                // DevicePolicyManager can report missing packages as hidden.
                // MATCH_UNINSTALLED_PACKAGES also returns installed, hidden apps.
                ApplicationInfo? app;
                try
                {
                    var manager = context.Context.PackageManager;
                    if (manager is null) return PackageVisibilityResult.Unavailable;
                    app = manager.GetApplicationInfo(package, AndroidSystemApi.GetInstalledApplicationFlags());
                }
                catch (PackageManager.NameNotFoundException) { return PackageVisibilityResult.Missing; }
                catch (Exception ex) when (AndroidRecoverableException.IsMatch(ex)) { return PackageVisibilityResult.Unavailable; }
                if (app is null || (app.Flags & ApplicationInfoFlags.Installed) == 0)
                    return PackageVisibilityResult.Missing;
                if (hidden && AndroidWorkProfilePackageClassifier.IsSystemApp(app))
                    return PackageVisibilityResult.SystemApp;
                return AndroidPolicyApi.TrySetApplicationHidden(context.PolicyManager, context.Admin, package,
                    hidden, "AgnosiaPackageHidden", out error) ? PackageVisibilityResult.Applied : PackageVisibilityResult.Rejected;
            }

            var outcome = await ApplyAsync(request.AfterInstall, Apply, static token => Task.Delay(500, token),
                cancellationToken).ConfigureAwait(false);
            if (outcome == PackageVisibilityResult.Unavailable)
                return Failure("Не удалось проверить состояние приложения в рабочем профиле.", "package_state_query_failed");
            if (outcome == PackageVisibilityResult.Missing)
                return Failure("Приложение не установлено в рабочем профиле.", "package_not_installed");
            if (outcome == PackageVisibilityResult.SystemApp)
                return Success("Системные приложения рабочего профиля не замораживаются Agnosia.");
            if (outcome == PackageVisibilityResult.Rejected)
                return Failure(error ?? "Не удалось изменить видимость приложения.", "package_policy_failed");
            // An explicit unfreeze ends monitoring only after Android confirms visibility.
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
