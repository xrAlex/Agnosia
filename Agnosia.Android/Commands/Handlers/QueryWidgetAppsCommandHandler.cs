#if AGNOSIA_ANDROID
using System.Diagnostics;
using System.Text.Json;
using Agnosia.Android.Services;
#endif

namespace Agnosia.Android.Commands.Handlers;

internal sealed record WidgetPackageInfo(string PackageName, string Label, long VersionCode, bool Hidden,
    bool AwaitingHide, bool HidePending, bool HideFailed, string? LaunchId);

internal sealed record QueryWidgetAppsRequest(string PageToken, int Offset, string? Revision = null,
    string[]? KnownPackageNames = null);

internal sealed record QueryWidgetAppsResponse(WidgetPackageInfo[] Apps, int NextOffset, bool HasMore, string Revision);

internal sealed class QueryWidgetAppsCommandHandler : IAndroidCommandHandler
{
    internal const int PageSize = 40;
    internal const int MaxApps = 10000;
    private static readonly WidgetSnapshotCache Snapshots = new(TimeProvider.System);
    public AndroidCommandKind Kind => AndroidCommandKind.QueryWidgetApps;

#if AGNOSIA_ANDROID
    public async Task<AndroidCommandResultEnvelope> ExecuteAsync(AndroidCommandEnvelope envelope,
        AndroidCommandExecutionContext context, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        AndroidCommandResultEnvelope Failure(string message, string code) =>
            AndroidCommandResultEnvelope.Failure(envelope.CorrelationId, envelope.Kind, context.Transport,
                message, code, stopwatch.Elapsed, "widget inventory");

        if (context.ActualProfile != AndroidCommandExecutionProfile.Work || context.PolicyManager is null
            || context.Admin is null || context.Context.PackageName is not { } self
            || !context.PolicyManager.IsProfileOwnerApp(self))
            return Failure("Work profile owner required.", "profile_owner_required");

        QueryWidgetAppsRequest? request;
        try
        {
            request = JsonSerializer.Deserialize(envelope.PayloadJson ?? "null",
                CommandJsonContext.Default.QueryWidgetAppsRequest);
        }
        catch (JsonException) { return Failure("Invalid widget query.", "invalid_request"); }

        if (request is null || string.IsNullOrWhiteSpace(request.PageToken) || request.PageToken.Length > 64
            || request.Offset < 0 || request.Offset > MaxApps
            || request.KnownPackageNames is { Length: > MaxApps }
            || request.Offset == 0 && request.Revision is not null
            || request.Offset != 0 && (string.IsNullOrWhiteSpace(request.Revision)
                                       || request.KnownPackageNames is not null))
            return Failure("Invalid widget query.", "invalid_request");

        try
        {
            QueryWidgetAppsResponse? page;
            if (request.Offset == 0)
            {
                var revision = Snapshots.Begin(request.PageToken);
                if (revision is null) return Failure("Widget inventory snapshot unavailable.", "widget_inventory_changed");
                try
                {
                    var apps = await Task.Run(() => AndroidAppInventoryApi.QueryWidgetApps(context.Context,
                        context.Context.PackageManager ?? throw new PackageInventoryUnavailableException(),
                        context.PolicyManager, context.Admin, request.KnownPackageNames,
                        HiddenAppSessionMonitorService.ReadWidgetState(), cancellationToken), cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    page = Snapshots.Publish(request.PageToken, revision, apps);
                }
                catch
                {
                    Snapshots.Cancel(request.PageToken, revision);
                    throw;
                }
            }
            else
            {
                cancellationToken.ThrowIfCancellationRequested();
                page = Snapshots.Next(request.PageToken, request.Revision!, request.Offset);
            }
            if (page is null) return Failure("Widget inventory changed or exceeds limit.", "widget_inventory_changed");
            var payload = JsonSerializer.Serialize(page, CommandJsonContext.Default.QueryWidgetAppsResponse);
            return AndroidCommandResultEnvelope.Success(envelope.CorrelationId, envelope.Kind, context.Transport,
                payload, "Widget inventory loaded.", stopwatch.Elapsed, "widget inventory");
        }
        catch (PackageInventoryUnavailableException)
        {
            return Failure("Work app inventory unavailable.", AndroidCommandContract.ErrorAppInventoryUnavailable);
        }
    }
#endif

}

// Each revision identifies one immutable snapshot. Offsets must be consumed in
// order, and the final page releases the snapshot.
internal sealed class WidgetSnapshotCache(TimeProvider clock)
{
    internal const int Capacity = 4;
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(15);
    private readonly Lock _sync = new();
    private readonly Dictionary<string, Snapshot> _snapshots = new(StringComparer.Ordinal);

    private sealed class Snapshot(string revision, long createdAt)
    {
        internal string Revision { get; } = revision;
        internal long CreatedAt { get; } = createdAt;
        internal WidgetPackageInfo[]? Apps { get; set; }
        internal int NextOffset { get; set; }
    }

    internal string? Begin(string token)
    {
        lock (_sync)
        {
            RemoveExpired();
            if (_snapshots.Count >= Capacity || _snapshots.ContainsKey(token)) return null;
            var revision = Guid.NewGuid().ToString("N");
            _snapshots.Add(token, new Snapshot(revision, clock.GetTimestamp()));
            return revision;
        }
    }

    internal QueryWidgetAppsResponse? Publish(string token, string revision, WidgetPackageInfo[] apps)
    {
        lock (_sync)
        {
            RemoveExpired();
            if (!_snapshots.TryGetValue(token, out var snapshot) || snapshot.Revision != revision
                || snapshot.Apps is not null) return null;
            if (apps.Length > QueryWidgetAppsCommandHandler.MaxApps)
            {
                _snapshots.Remove(token);
                return null;
            }
            snapshot.Apps = apps.ToArray();
            return ReadPage(token, snapshot, 0);
        }
    }

    internal QueryWidgetAppsResponse? Next(string token, string revision, int offset)
    {
        lock (_sync)
        {
            RemoveExpired();
            if (!_snapshots.TryGetValue(token, out var snapshot) || snapshot.Revision != revision
                || snapshot.Apps is null || offset != snapshot.NextOffset) return null;
            return ReadPage(token, snapshot, offset);
        }
    }

    internal void Cancel(string token, string revision)
    {
        lock (_sync)
            if (_snapshots.TryGetValue(token, out var snapshot) && snapshot.Revision == revision)
                _snapshots.Remove(token);
    }

    private QueryWidgetAppsResponse ReadPage(string token, Snapshot snapshot, int offset)
    {
        var apps = snapshot.Apps!;
        var count = Math.Min(QueryWidgetAppsCommandHandler.PageSize, apps.Length - offset);
        var next = offset + count;
        var hasMore = next < apps.Length;
        snapshot.NextOffset = next;
        if (!hasMore) _snapshots.Remove(token);
        return new QueryWidgetAppsResponse(apps.AsSpan(offset, count).ToArray(), next, hasMore, snapshot.Revision);
    }

    private void RemoveExpired()
    {
        var now = clock.GetTimestamp();
        foreach (var token in _snapshots.Where(pair => clock.GetElapsedTime(pair.Value.CreatedAt, now) >= Lifetime)
                     .Select(pair => pair.Key).ToArray())
            _snapshots.Remove(token);
    }
}
