using Agnosia.Android.Api.Platform;
using Agnosia.Android.Commands;
using Agnosia.Android.Commands.Handlers;
using Agnosia.Models;

namespace Agnosia.Android.Widgets;

// Persisted numeric values must remain stable across widget upgrades.
internal enum WidgetStatus { Frozen, Isolated, AndroidManaged, Pending, HideFailed }

internal sealed record WidgetApp(string PackageName, string Label, WidgetStatus Status,
    string? LaunchId = null, long VersionCode = 0)
{
    internal bool IsIsolated => Status != WidgetStatus.AndroidManaged;
    internal bool IsActive => Status is WidgetStatus.Isolated or WidgetStatus.Pending or WidgetStatus.HideFailed;

    internal static QueryAppIconsRequest IconRequest(WidgetApp[] missing) =>
        new(missing.Select(app => app.PackageName).ToArray(), WidgetSize: true,
            ExpectedVersions: missing.ToDictionary(app => app.PackageName, app => app.VersionCode, StringComparer.Ordinal));

    internal static WidgetApp[] MissingVersionedIcons(WidgetApp[] requested, IReadOnlyDictionary<string, byte[]?> icons) =>
        requested.Where(app => app.VersionCode > 0 && icons.GetValueOrDefault(app.PackageName) is not { Length: > 0 })
            .ToArray();

    // A UI request can finish after a newer catalogue has invalidated the previous icon.
    internal byte[]? MatchingActivityIcon(QueryAppIconsResponse response) =>
        (response.VersionCodes?.GetValueOrDefault(PackageName) ?? 0) == VersionCode
            ? response.Icons.GetValueOrDefault(PackageName)
            : null;

    // Only a callback for the current launch may close it. A manual policy change has no launch ID.
    internal WidgetApp Apply(WidgetStatus status, string? launchId)
    {
        if (status != WidgetStatus.Isolated && launchId is not null && LaunchId != launchId) return this;
        return this with
        {
            Status = status,
            LaunchId = status is WidgetStatus.Frozen or WidgetStatus.AndroidManaged ? null : launchId
        };
    }

    // A signed state query is authoritative even after a process restart or replacement launch.
    internal WidgetApp Confirm(PackageStateSnapshot state) =>
        state.Result.Succeeded && state.Installed && (state.Hidden || state.AwaitingHide.HasValue)
            ? Confirm(state.Hidden, state.AwaitingHide == true, state.HidePending, state.HideFailed, state.LaunchId)
            : this;

    internal WidgetApp Confirm(bool hidden, bool isolated, bool pending, bool failed, string? launchId) =>
        this with
        {
            Status = StatusFor(hidden, isolated, pending, failed),
            LaunchId = !hidden && isolated ? launchId : null
        };

    internal static WidgetStatus StatusFor(bool hidden, bool isolated, bool pending = false, bool failed = false) =>
        hidden ? WidgetStatus.Frozen :
        failed ? WidgetStatus.HideFailed :
        pending ? WidgetStatus.Pending :
        isolated ? WidgetStatus.Isolated : WidgetStatus.AndroidManaged;

    internal WidgetApp ApplyFreezeOutcome(WidgetFreezeOutcome outcome)
    {
        if (PackageName != outcome.PackageName || !IsActive ||
            LaunchId is not null && LaunchId != outcome.LaunchId) return this;
        return Confirm(outcome.Hidden, true, !outcome.Hidden, !outcome.Hidden, outcome.LaunchId);
    }

    internal static WidgetApp[] FromPackages(IEnumerable<WidgetPackageInfo> packages) =>
        Sort(packages.Select(p => new WidgetApp(p.PackageName, p.Label,
            StatusFor(p.Hidden, p.AwaitingHide, p.HidePending, p.HideFailed),
            !p.Hidden && p.AwaitingHide ? p.LaunchId : null, p.VersionCode)));

    public static WidgetApp[] FromInventory(IEnumerable<AppServiceModel> apps, WidgetSnapshot? previous = null)
    {
        var known = previous?.Apps.ToDictionary(app => app.PackageName, StringComparer.Ordinal);
        return Sort(apps.Where(app => !app.IsSystem && app.CanLaunch && (app.IsInstalled || app.IsHidden)
                                     && !string.IsNullOrWhiteSpace(app.PackageName))
            .DistinctBy(app => app.PackageName, StringComparer.Ordinal)
            .Select(app =>
            {
                var old = known?.GetValueOrDefault(app.PackageName);
                var status = StatusFor(app.IsHidden, app.IsIsolationEnabled);
                // The dashboard does not distinguish a pending/failed hide from an active session.
                if (status == WidgetStatus.Isolated && old?.Status is WidgetStatus.Pending or WidgetStatus.HideFailed)
                    status = old.Status;
                return new WidgetApp(app.PackageName, string.IsNullOrWhiteSpace(app.Label) ? app.PackageName : app.Label,
                    status, !app.IsHidden && app.IsIsolationEnabled ? old?.LaunchId : null,
                    app.VersionCode > 0 ? app.VersionCode : old?.VersionCode ?? 0);
            }));
    }

    private static WidgetApp[] Sort(IEnumerable<WidgetApp> apps) => apps
        .OrderBy(app => app.Label, StringComparer.CurrentCultureIgnoreCase)
        .ThenBy(app => app.PackageName, StringComparer.Ordinal).ToArray();
}

internal sealed record WidgetFreezeUpdate(long ProfileSerial, WidgetFreezeOutcome[] Outcomes);

internal sealed record WidgetHideResult(long ProfileSerial, string Package, string LaunchId, bool Hidden);

internal sealed record WidgetSnapshot(long ProfileSerial, WidgetApp[] Apps, bool Complete = false)
{
    // A delayed failure must not undo a successful retry or affect a later launch.
    internal WidgetSnapshot ApplyHideResult(WidgetHideResult result)
    {
        if (result.ProfileSerial != ProfileSerial || string.IsNullOrEmpty(result.LaunchId)) return this;
        var index = Array.FindIndex(Apps, a => a.PackageName == result.Package && a.IsActive &&
                                               a.LaunchId == result.LaunchId);
        if (index < 0) return this;
        var updated = Apps[index].Apply(result.Hidden ? WidgetStatus.Frozen : WidgetStatus.HideFailed, result.LaunchId);
        if (updated == Apps[index]) return this;
        var copy = Apps.ToArray();
        copy[index] = updated;
        return this with { Apps = copy };
    }

    internal bool ApplyFreezeUpdate(WidgetFreezeUpdate update)
    {
        if (ProfileSerial != update.ProfileSerial || update.Outcomes.Length == 0) return false;
        var byPackage = update.Outcomes.ToDictionary(o => o.PackageName, StringComparer.Ordinal);
        var changed = false;
        for (var i = 0; i < Apps.Length; i++)
        {
            if (!byPackage.TryGetValue(Apps[i].PackageName, out var outcome)) continue;
            var app = Apps[i].ApplyFreezeOutcome(outcome);
            if (app == Apps[i]) continue;
            Apps[i] = app;
            changed = true;
        }
        return changed;
    }

    internal WidgetApp? Find(long serial, string package) =>
        serial >= 0 && ProfileSerial == serial ? Apps.FirstOrDefault(app => app.PackageName == package) : null;

    // A partial query should allow appearance changes without losing the user's
    // saved order. It cannot authorize a new package the profile did not report.
    internal bool CanSavePackages(string[] packages, string[] saved)
    {
        var allowed = Apps.Select(a => a.PackageName).ToHashSet(StringComparer.Ordinal);
        if (!Complete) allowed.UnionWith(saved);
        return packages.All(allowed.Contains);
    }

    internal WidgetSnapshot RemoveMissing(string package, PackageStateSnapshot state)
    {
        if (!state.Result.Succeeded || state.Installed || state.Hidden) return this;
        // Drop a dead button immediately. Keep its selection until a complete
        // inventory confirms that this was not a package replacement in progress.
        return this with { Apps = Apps.Where(a => a.PackageName != package).ToArray(), Complete = false };
    }

    internal WidgetApp[] Select(WidgetKind kind, WidgetSettings settings)
    {
        if (kind == WidgetKind.FreezeAll) return [];
        if (kind == WidgetKind.Single)
            return settings.Packages is [var package] && Find(ProfileSerial, package) is { } single ? [single] : [];

        var includeNew = settings.AutoAdd && settings.Content != WidgetContent.Selected;
        var order = settings.Packages.Distinct(StringComparer.Ordinal).Index()
            .ToDictionary(pair => pair.Item, pair => pair.Index, StringComparer.Ordinal);
        var apps = Apps.Where(a => (includeNew || order.ContainsKey(a.PackageName))
                                   && (settings.Content != WidgetContent.Isolated || a.IsIsolated));
        // The catalog is already alphabetised. OrderBy remains stable for auto-added packages.
        return settings.Order == WidgetOrder.Manual
            ? apps.OrderBy(a => order.GetValueOrDefault(a.PackageName, int.MaxValue)).ToArray()
            : apps.ToArray();
    }
}

internal readonly record struct WidgetSize(int Width, int Height)
{
    // RemoteViews receives the inner bounds, in dp, after launcher padding.
    internal int Columns => Math.Clamp((Width + 39) / 78, 2, 6);
    // Quickstep can expose 131 dp for one row and 218 dp for two. Keep a
    // single row under 140 dp and reserve another 96 dp per additional row.
    internal int Rows => Math.Clamp(1 + Math.Max(0, Height - 44) / 96, 1, 5);
}

// Reserve one cell for paging only when the current selection overflows.
internal readonly record struct WidgetGrid(int Columns, int Start, int Count, int NextStart, int NextCell = -1)
{
    // Compare the rendered page, including its paging action. LaunchId is used
    // for reconciliation and does not change a cell's appearance or action.
    internal static bool PageChanged(WidgetSize size, int start, WidgetApp[] before, WidgetApp[] after)
    {
        var oldGrid = Fit(size.Width, size.Height, before.Length, start);
        var newGrid = Fit(size.Width, size.Height, after.Length, start);
        if (oldGrid != newGrid) return true;

        for (var i = 0; i < oldGrid.Count; i++)
        {
            var oldApp = before[oldGrid.Start + i];
            var newApp = after[newGrid.Start + i];
            if (oldApp.PackageName != newApp.PackageName || oldApp.Label != newApp.Label ||
                oldApp.Status != newApp.Status || oldApp.VersionCode != newApp.VersionCode) return true;
        }

        return false;
    }

    public static WidgetGrid Fit(int widthDp, int heightDp, int total, int start)
    {
        var size = new WidgetSize(widthDp, heightDp);
        var columns = size.Columns;
        var capacity = columns * size.Rows;
        if (total <= capacity) return new(Math.Max(1, Math.Min(columns, total)), 0, total, -1);

        var pageSize = capacity - 1;
        // The launcher can switch layouts without calling us. An item offset
        // keeps the first visible app stable when the page capacity changes.
        if (start < 0 || start >= total) start = 0;
        var count = Math.Min(total - start, pageSize);
        var nextStart = start + count == total ? 0 : start + count;
        // Keep the target in the bottom-right corner, including on a short last page.
        return new(columns, start, count, nextStart, pageSize);
    }
}
