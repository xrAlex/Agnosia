using System.Text.Json;
using System.Text.Json.Serialization;
using Agnosia.Android.Api.Commands;
#if AGNOSIA_ANDROID
using System.Diagnostics;
#endif

namespace Agnosia.Android.Commands.Handlers;

internal sealed class QueryAppIconsCommandHandler : IAndroidCommandHandler
{
    public AndroidCommandKind Kind => AndroidCommandKind.QueryAppIcons;

#if AGNOSIA_ANDROID
    public async Task<AndroidCommandResultEnvelope> ExecuteAsync(
        AndroidCommandEnvelope envelope,
        AndroidCommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var stopwatch = Stopwatch.StartNew();
        var request = DeserializeRequest(envelope.PayloadJson);
        if (request.PackageNames.Length == 0)
            return Success(envelope, context, stopwatch, new QueryAppIconsResponse(new Dictionary<string, byte[]?>(StringComparer.Ordinal)));

        if (context.Context.PackageManager is not { } packageManager)
            return Failure(envelope, context, stopwatch, "PackageManager is unavailable.", "package_manager_unavailable");

        var response = await Task.Run(() =>
        {
            var loadedIcons = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
            Dictionary<string, long>? versions = null;
            foreach (var packageName in request.PackageNames.Distinct(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (request.WidgetSize)
                {
                    loadedIcons[packageName] = AndroidAppInventoryApi.TryLoadMatchingWidgetIcon(
                        context.Context, packageManager, packageName, request.ExpectedVersions?.GetValueOrDefault(packageName) ?? 0);
                    continue;
                }
                loadedIcons[packageName] = AndroidAppIconWarmupQueue.TryLoadCachedOrQueue(
                    context.Context, packageManager, packageName, out var versionCode);
                if (versionCode > 0 && context.Transport == AndroidCommandTransportKind.Activity)
                    (versions ??= new(StringComparer.Ordinal))[packageName] = versionCode;
            }

            return new QueryAppIconsResponse(loadedIcons, versions);
        }, cancellationToken).ConfigureAwait(false);

        return Success(envelope, context, stopwatch, response);
    }

    private static QueryAppIconsRequest DeserializeRequest(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
            return QueryAppIconsRequest.Empty;

        try
        {
            return JsonSerializer.Deserialize(payloadJson, CommandJsonContext.Default.QueryAppIconsRequest) ?? QueryAppIconsRequest.Empty;
        }
        catch (JsonException)
        {
            return QueryAppIconsRequest.Empty;
        }
    }

    private static AndroidCommandResultEnvelope Success(
        AndroidCommandEnvelope envelope,
        AndroidCommandExecutionContext context,
        Stopwatch stopwatch,
        QueryAppIconsResponse response)
    {
        var payloadJson = JsonSerializer.Serialize(response, CommandJsonContext.Default.QueryAppIconsResponse);

        stopwatch.Stop();
        return AndroidCommandResultEnvelope.Success(
            envelope.CorrelationId,
            envelope.Kind,
            context.Transport,
            payloadJson,
            "App icon batch query completed.",
            stopwatch.Elapsed,
            $"iconCount={response.Icons.Count}");
    }

    private static AndroidCommandResultEnvelope Failure(
        AndroidCommandEnvelope envelope,
        AndroidCommandExecutionContext context,
        Stopwatch stopwatch,
        string message,
        string errorCode)
    {
        stopwatch.Stop();
        return AndroidCommandResultEnvelope.Failure(
            envelope.CorrelationId,
            envelope.Kind,
            context.Transport,
            message,
            errorCode,
            stopwatch.Elapsed,
            string.Empty);
    }
#endif
}

internal sealed record QueryAppIconsRequest(
    [property: JsonPropertyName(AndroidCommandContract.ExtraPackages)]
    string[] PackageNames,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool WidgetSize = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyDictionary<string, long>? ExpectedVersions = null)
{
    public static QueryAppIconsRequest Empty { get; } = new([]);
}

internal sealed record QueryAppIconsResponse(
    [property: JsonPropertyName(AndroidCommandContract.ResultIconsBundle)]
    IReadOnlyDictionary<string, byte[]?> Icons,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyDictionary<string, long>? VersionCodes = null);
