using System.Text;
using Agnosia.Android.Api.Platform;
using Agnosia.Models;
#if AGNOSIA_ANDROID
using System.Diagnostics;
using System.Text.Json;
using Agnosia.Android.Packages;
#endif

namespace Agnosia.Android.Commands.Handlers;

internal sealed record AppRiskRequest(string PackageName, bool AnalyzeCode, Guid OperationId = default,
    bool Poll = false, bool Cancel = false);

internal static class AppRiskCommandContract
{
    // Keep a single report comfortably within the Binder transaction limit.
    public const int MaxResponseBytes = 64 * 1024;
    public const string PendingPayload = "{\"pending\":true}";

    public static bool IsTransientPollFailure(string? code) => code is
        "provider_busy" or "provider_timeout" or "command_timeout" or "transport_exception"
        or "provider_unavailable" or "profile_unavailable" or "transport_missing";

    // A busy provider rejected the request before creating the operation. Retry
    // the start, not a poll for an operation that does not exist.
    public static TimeSpan? BackgroundStartDelay(string? error, int attempt) =>
        error == "provider_busy" && attempt is >= 0 and < 5
            ? TimeSpan.FromSeconds(1 << attempt) : null;

    public static bool IsValidPackageName(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 255) return false;
        var segmentStart = true;
        foreach (var ch in value)
        {
            if (ch == '.')
            {
                if (segmentStart) return false;
                segmentStart = true;
                continue;
            }
            if (!(char.IsAsciiLetter(ch) || ch == '_' || (!segmentStart && char.IsAsciiDigit(ch))))
                return false;
            segmentStart = false;
        }
        return !segmentStart;
    }

    public static AppSnapshot? Apply(AppSnapshot app, AppServiceModel? result)
    {
        if (app.IsSystem || result is null || result.IsSystem
            || !string.Equals(app.PackageName, result.PackageName, StringComparison.Ordinal)) return null;

        return app with
        {
            PermissionRiskAvailable = result.PermissionRiskAvailable,
            PermissionRiskLevel = result.PermissionRiskLevel,
            RiskyPermissions = result.RiskyPermissions,
            MatchedPermissionRiskRuleIds = result.MatchedPermissionRiskRuleIds,
            PermissionRiskScore = result.PermissionRiskScore,
            PermissionRiskRawScore = result.PermissionRiskRawScore,
            PermissionRiskConfidence = result.PermissionRiskConfidence,
            PermissionRiskScoreBreakdown = result.PermissionRiskScoreBreakdown,
            ManifestPermissions = result.ManifestPermissions,
            RuntimePermissions = result.RuntimePermissions,
            PermissionRiskFindings = result.PermissionRiskFindings,
            PermissionRiskUnavailableChecks = result.PermissionRiskUnavailableChecks,
            PermissionRiskEvaluatedAtUtc = result.PermissionRiskEvaluatedAtUtc,
            PrivacyReport = result.PrivacyReport
        };
    }

    public static AppServiceModel WithoutUnrelatedData(AppServiceModel result) => new()
    {
        PackageName = result.PackageName,
        Label = result.PackageName,
        IsSystem = result.IsSystem,
        PermissionRiskAvailable = result.PermissionRiskAvailable,
        PermissionRiskLevel = result.PermissionRiskLevel,
        RiskyPermissions = result.RiskyPermissions,
        MatchedPermissionRiskRuleIds = result.MatchedPermissionRiskRuleIds,
        PermissionRiskScore = result.PermissionRiskScore,
        PermissionRiskRawScore = result.PermissionRiskRawScore,
        PermissionRiskConfidence = result.PermissionRiskConfidence,
        PermissionRiskScoreBreakdown = result.PermissionRiskScoreBreakdown,
        ManifestPermissions = result.ManifestPermissions,
        RuntimePermissions = result.RuntimePermissions,
        PermissionRiskFindings = result.PermissionRiskFindings,
        PermissionRiskUnavailableChecks = result.PermissionRiskUnavailableChecks,
        PermissionRiskEvaluatedAtUtc = result.PermissionRiskEvaluatedAtUtc,
        PrivacyReport = result.PrivacyReport
    };
}

// Only the latest operation is addressable. A poll never starts work.
internal sealed class AppRiskOperationStore<T>(TimeProvider clock, TimeSpan lifetime)
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _slot = new(1, 1);
    private Entry? _entry;

    private sealed record Entry(Guid Id, string Package, DateTimeOffset Expires,
        CancellationTokenSource Cancellation, Task<T?> Result);

    public Task<T?>? Start(Guid id, string package, Func<CancellationToken, Task<T?>> work)
    {
        if (id == Guid.Empty) return null;
        lock (_gate)
        {
            if (_entry is { } existing && existing.Id == id && existing.Package == package)
                return existing.Result;
            CancelEntry();
            var cancellation = new CancellationTokenSource(lifetime, clock);
            var token = cancellation.Token;
            var result = Task.Run(async () =>
            {
                try
                {
                    await _slot.WaitAsync(token).ConfigureAwait(false);
                    try { return await work(token).ConfigureAwait(false); }
                    finally { _slot.Release(); }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return default; }
                catch (Exception) { return default; }
            });
            _entry = new Entry(id, package, clock.GetUtcNow() + lifetime, cancellation, result);
            _ = ExpireAsync(id, cancellation, result, lifetime);
            return result;
        }
    }

    public Task<T?>? Poll(Guid id, string package)
    {
        lock (_gate)
            return _entry is { } entry && entry.Id == id && entry.Package == package && clock.GetUtcNow() < entry.Expires
                ? entry.Result : null;
    }

    public void Cancel(Guid id, string package)
    {
        lock (_gate)
            if (_entry is { } entry && entry.Id == id && entry.Package == package)
                CancelEntry();
    }

    public void CancelPending()
    {
        lock (_gate) CancelEntry();
    }

    private void CancelEntry()
    {
        if (_entry is not { } entry) return;
        _entry = null;
        entry.Cancellation.Cancel();
    }

    private async Task ExpireAsync(Guid id, CancellationTokenSource cancellation, Task<T?> result, TimeSpan delay)
    {
        var deadline = Task.Delay(delay, clock);
        if (await Task.WhenAny(result, deadline).ConfigureAwait(false) == result)
            await Task.WhenAny(deadline, Task.Delay(TimeSpan.FromSeconds(5), clock)).ConfigureAwait(false);
        lock (_gate)
        {
            if (_entry?.Id == id && ReferenceEquals(_entry.Cancellation, cancellation))
            {
                _entry = null;
                cancellation.Cancel();
            }
            cancellation.Dispose();
        }
    }
}

internal sealed class QueryAppRiskCommandHandler : IAndroidCommandHandler
{
    public AndroidCommandKind Kind => AndroidCommandKind.QueryAppRisk;

    private static readonly AppRiskOperationStore<AppServiceModel> Operations =
        new(TimeProvider.System, TimeSpan.FromSeconds(20));

    internal static void CancelPending() => Operations.CancelPending();

#if AGNOSIA_ANDROID
    public async Task<AndroidCommandResultEnvelope> ExecuteAsync(
        AndroidCommandEnvelope envelope, AndroidCommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        AndroidCommandResultEnvelope Failure(string code) => AndroidCommandResultEnvelope.Failure(
            envelope.CorrelationId, envelope.Kind, context.Transport,
            "Не удалось проверить приложение.", code, stopwatch.Elapsed, string.Empty);

        AppRiskRequest? request;
        try
        {
            if (envelope.PayloadJson is not { Length: <= 1024 } payload) return Failure("invalid_request");
            request = JsonSerializer.Deserialize(payload, CommandJsonContext.Default.AppRiskRequest);
        }
        catch (JsonException)
        {
            return Failure("invalid_request");
        }

        if (context.ActualProfile != AndroidCommandExecutionProfile.Work
            || envelope.TargetProfile != AndroidCommandTargetProfile.Work
            || context.PolicyManager is null || context.Admin is null
            || !context.PolicyManager.IsProfileOwnerApp(context.Context.PackageName!)
            || request is null || !AppRiskCommandContract.IsValidPackageName(request.PackageName))
            return Failure("invalid_profile_or_package");

        cancellationToken.ThrowIfCancellationRequested();
        if (request.Cancel)
        {
            if (context.Transport != AndroidCommandTransportKind.Provider) return Failure("operation_expired");
            Operations.Cancel(request.OperationId, request.PackageName);
            return AndroidCommandResultEnvelope.Success(envelope.CorrelationId, envelope.Kind, context.Transport,
                null, "Проверка отменена.", stopwatch.Elapsed, "cancelled");
        }
        if (request.Poll && (!request.AnalyzeCode || context.Transport != AndroidCommandTransportKind.Provider))
            return Failure("operation_expired");
        AppServiceModel? result;
        if (request.AnalyzeCode && context.Transport == AndroidCommandTransportKind.Provider)
        {
            var operation = request.Poll
                ? Operations.Poll(request.OperationId, request.PackageName)
                : Operations.Start(request.OperationId, request.PackageName, token =>
                    AndroidAppInventoryApi.QueryAppRiskAsync(context.Context, request.PackageName, true, token));
            if (operation is null) return Failure("operation_expired");
            if (!operation.IsCompleted)
                await Task.WhenAny(operation, Task.Delay(TimeSpan.FromMilliseconds(180), cancellationToken))
                    .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!operation.IsCompleted)
                return AndroidCommandResultEnvelope.Success(envelope.CorrelationId, envelope.Kind, context.Transport,
                    AppRiskCommandContract.PendingPayload, "Проверка продолжается.", stopwatch.Elapsed, "pending");
            result = await operation.ConfigureAwait(false);
        }
        else
        {
            result = await Task.Run(() => AndroidAppInventoryApi.QueryAppRiskAsync(
                context.Context, request.PackageName, request.AnalyzeCode, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (result is null || result.IsSystem || !string.Equals(result.PackageName, request.PackageName, StringComparison.Ordinal))
            return Failure("package_unavailable");

        var json = JsonSerializer.Serialize(AppRiskCommandContract.WithoutUnrelatedData(result),
            CommandJsonContext.Default.AppServiceModel);
        if (Encoding.UTF8.GetByteCount(json) > AppRiskCommandContract.MaxResponseBytes)
            return Failure("response_too_large");
        return AndroidCommandResultEnvelope.Success(envelope.CorrelationId, envelope.Kind, context.Transport,
            json, "Проверка приложения завершена.", stopwatch.Elapsed, "work-profile");
    }
#endif
}
