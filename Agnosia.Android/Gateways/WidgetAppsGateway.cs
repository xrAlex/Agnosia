using System.Text.Json;
using Agnosia.Android.Commands;
using Agnosia.Android.Commands.Handlers;
using Android.Content;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Gateways;

internal sealed record WidgetInventory(WidgetPackageInfo[] Apps, bool Complete);

internal static class WidgetAppsGateway
{
    internal static async Task<WidgetInventory?> QueryAsync(Context context, CancellationToken token,
        IEnumerable<string>? previousPackages = null, bool foregroundEditor = false)
    {
        var pageToken = Guid.NewGuid().ToString("N");
        string? revision = null;
        string[]? candidates = null;
        var apps = new List<WidgetPackageInfo>();
        var center = ServiceRegistry.GetRequiredService<AndroidCommandCenter>();

        while (true)
        {
            token.ThrowIfCancellationRequested();
            var request = new QueryWidgetAppsRequest(pageToken, apps.Count, revision, apps.Count == 0 ? candidates : null);
            var envelope = new AndroidCommandEnvelope(Guid.NewGuid(), AndroidCommandKind.QueryWidgetApps,
                AndroidCommandTargetProfile.Work, AndroidCommandInteractivity.NonInteractive,
                AndroidCommandPriority.Background, TimeSpan.FromSeconds(30),
                JsonSerializer.Serialize(request, CommandJsonContext.Default.QueryWidgetAppsRequest))
                { ProviderOnly = !foregroundEditor };
            var result = await center.ExecuteAsync(envelope, token).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                if (apps.Count == 0 && candidates is null
                    && result.ErrorCode == AndroidCommandContract.ErrorAppInventoryUnavailable)
                {
                    candidates = AndroidWorkProfileAppCandidates.Collect(context, token)
                        .Concat(previousPackages ?? [])
                        .Where(name => !string.IsNullOrWhiteSpace(name) && name.Length <= 255)
                        .Distinct(StringComparer.Ordinal)
                        .Take(QueryWidgetAppsCommandHandler.MaxApps + 1)
                        .ToArray();
                    if (candidates.Length > QueryWidgetAppsCommandHandler.MaxApps
                        || JsonSerializer.SerializeToUtf8Bytes(candidates, CommandJsonContext.Default.StringArray).Length > 128 * 1024)
                        return null;
                    if (candidates.Length > 0) continue;
                }
                return null;
            }

            QueryWidgetAppsResponse? page;
            try
            {
                page = JsonSerializer.Deserialize(result.PayloadJson ?? "null", CommandJsonContext.Default.QueryWidgetAppsResponse);
            }
            catch (JsonException)
            {
                Log.Warn("AgnosiaWidget", "Invalid widget inventory response.");
                return null;
            }
            if (page?.Apps is null || string.IsNullOrWhiteSpace(page.Revision)
                || revision is not null && !string.Equals(revision, page.Revision, StringComparison.Ordinal)
                || page.Apps.Length > QueryWidgetAppsCommandHandler.PageSize
                || page.NextOffset != apps.Count + page.Apps.Length
                || page.NextOffset > QueryWidgetAppsCommandHandler.MaxApps
                || page.HasMore && page.Apps.Length == 0)
                return null;

            revision = page.Revision;
            apps.AddRange(page.Apps);
            if (!page.HasMore)
                return apps.All(app => app is not null && !string.IsNullOrWhiteSpace(app.PackageName))
                       && apps.Select(app => app.PackageName).Distinct(StringComparer.Ordinal).Count() == apps.Count
                    ? new WidgetInventory(apps.ToArray(), candidates is null) : null;
        }
    }
}
