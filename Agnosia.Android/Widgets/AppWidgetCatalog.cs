using Agnosia.Android.Commands.Handlers;
using Agnosia.Models;
using Android.Appwidget;
using Android.Content;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Widgets;

internal readonly record struct WidgetProfile(long Serial, bool Paused)
{
    internal static long StoredSerial => ServiceRegistry.GetRequiredService<LocalStorageManager>()
        .GetLong(StorageKeys.ManagedProfileUserSerial, -1);

    internal static WidgetProfile Read(Context context)
    {
        var profile = AndroidWorkProfileDiagnosticsReader.Read(context);
        return new WidgetProfile(profile.ManagedProfileExists ? profile.ManagedProfileUserSerial ?? -1 : -1,
            profile.QuietModeEnabled == true || profile.UserUnlocked == false || profile.UserRunning == false);
    }
}

internal enum WidgetRefresh { Cached, Interaction, IfStale, Force, WorkSignal, ProfileUnavailable, ProfileRemoved, OpenEditor, SaveEditor }

internal sealed record WidgetDashboardData(long ProfileSerial, IReadOnlyList<AppServiceModel>? Inventory = null,
    QueryAppIconsResponse? Icons = null);

internal sealed record WidgetStatusChange(string Package, WidgetStatus? Status, string? LaunchId,
    long? ProfileSerial = null, AndroidCommandCenter? ForegroundCenter = null);

internal static class AppWidgetCatalog
{
    private const string Tag = "AgnosiaWidget";
    private static readonly SemaphoreSlim Updates = new(1, 1);
    private static readonly WidgetProfileReads Reads = new();
    private static int _retryScheduled;
    private static long? _lastInventoryRead;
    private static WidgetProfile? _renderedProfile;

    internal static void OnInventory(long serial, IReadOnlyList<AppServiceModel> inventory) =>
        _ = Task.Run(() => UpdateAsync(global::Android.App.Application.Context, WidgetRefresh.IfStale,
            dashboard: new(serial, Inventory: inventory)));

    // Activity-only profiles have no background provider. Reuse icons already requested by the UI.
    internal static void OnActivityIcons(long serial, QueryAppIconsResponse icons)
    {
        if (icons.Icons.Values.Any(png => png is { Length: > 0 }))
            _ = Task.Run(() => UpdateAsync(global::Android.App.Application.Context, dashboard: new(serial, Icons: icons)));
    }

    internal static void OnStatusChanged(string packageName, WidgetStatus status, string? launchId = null) =>
        _ = Task.Run(() => UpdateAsync(global::Android.App.Application.Context, change: new(packageName, status, launchId)));

    internal static Task RefreshAsync(Context context) => Task.Run(() => UpdateAsync(context, WidgetRefresh.Force));
    internal static Task RedrawAsync(Context context) => Task.Run(() => UpdateAsync(context));

    internal static async Task<OperationResult> SaveAsync(Context context, int widgetId, long expectedSerial, WidgetSettings settings,
        CancellationToken token)
    {
        await Updates.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (AppWidgetManager.GetInstance(context) is not { } manager ||
                !WidgetStore.Instances(context, manager).TryGetValue(widgetId, out var kind) ||
                kind == WidgetKind.FreezeAll || AgnosiaUtilities.IsProfileOwner(context))
                return OperationResult.Failure("Виджет удалён. Обновите список.");
            var profile = WidgetProfile.Read(context);
            var store = new WidgetStore(context);
            var snapshot = store.ReadSnapshot();
            if (profile.Serial < 0 || profile.Serial != expectedSerial || snapshot?.ProfileSerial != profile.Serial)
                return OperationResult.Failure("Сначала обновите список рабочих приложений.");
            var packages = settings.Packages.Distinct(StringComparer.Ordinal).ToArray();
            if (!snapshot.CanSavePackages(packages, store.ReadSettings(widgetId, kind).Packages))
                return OperationResult.Failure("Список приложений изменился. Обновите виджет и повторите выбор.");
            if (kind == WidgetKind.Single && packages.Length != 1)
                return OperationResult.Failure("Выберите одно приложение.");
            store.Save(widgetId, settings with
            {
                Packages = packages,
                Content = kind == WidgetKind.Single ? WidgetContent.Selected : settings.Content,
                AutoAdd = kind == WidgetKind.Apps && settings.Content != WidgetContent.Selected && settings.AutoAdd,
                Transparency = Math.Clamp(settings.Transparency, 0, 100)
            });
        }
        finally { Updates.Release(); }
        await UpdateAsync(context, WidgetRefresh.SaveEditor, widgetId).ConfigureAwait(false);
        return OperationResult.Success("Настройки сохранены.");
    }

    // The cache only describes the last view. Policy is checked again inside the work profile.
    internal static async Task UpdateAsync(Context context, WidgetRefresh mode = WidgetRefresh.Cached,
        int widgetId = -1, int? start = null, WidgetDashboardData? dashboard = null, WidgetStatusChange? change = null,
        bool retry = true, WidgetFreezeUpdate? freeze = null, WidgetHideResult? hide = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        try
        {
            if (AppWidgetManager.GetInstance(context) is not { } manager) return;
            if (mode is WidgetRefresh.ProfileUnavailable or WidgetRefresh.ProfileRemoved or WidgetRefresh.WorkSignal)
            {
                var current = WidgetProfile.Read(context);
                if (mode != WidgetRefresh.WorkSignal || current.Paused)
                    Reads.ProfileChanged(current.Serial, current.Paused);
            }
            await Updates.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                var instances = WidgetStore.Instances(context, manager);
                if (instances.Count == 0)
                {
                    _renderedProfile = null;
                    WidgetPackageObserver.Track(context, -1);
                    if (dashboard is null && change is null)
                    {
                        var unused = new WidgetStore(context);
                        var old = unused.ReadSnapshot();
                        WidgetProfileSignal.Track(context, -1, old?.ProfileSerial ?? -1);
                        unused.Clear(old);
                    }
                    return;
                }
                AgnosiaRuntime.Initialize(context);
                if (AgnosiaUtilities.IsProfileOwner(context)) return;
                Receivers.CommandProfileAvailabilityReceiver.EnsureRegistered(context);
                var store = new WidgetStore(context);
                var previous = store.ReadSnapshot();
                var readVersion = Reads.Version;
                var profile = WidgetProfile.Read(context);
                if (dashboard is not null && dashboard.ProfileSerial != profile.Serial) return;
                var inventory = dashboard?.Inventory;
                WidgetProfileSignal.Track(context, profile.Serial, previous?.ProfileSerial ?? -1);
                WidgetPackageObserver.Track(context, !profile.Paused && ProviderTransportOptions.Enabled ? profile.Serial : -1);
                if (change?.ProfileSerial is { } expectedSerial && profile.Serial != expectedSerial) change = null;
                if (change is { Status: not null } policy) WidgetPackageObserver.PolicyChanged(policy.Package);
                if (freeze?.ProfileSerial == profile.Serial)
                    foreach (var outcome in freeze.Outcomes) WidgetPackageObserver.PolicyChanged(outcome.PackageName);
                if (mode == WidgetRefresh.ProfileRemoved && profile.Serial < 0 ||
                    previous is not null && profile.Serial >= 0 && profile.Serial != previous.ProfileSerial)
                {
                    store.Clear(previous);
                    previous = null;
                    _lastInventoryRead = null;
                }
                if (start is >= 0 && instances.TryGetValue(widgetId, out var targetKind) && targetKind == WidgetKind.Apps)
                    store.SetPageStart(widgetId, start.Value);
                var snapshot = profile.Serial < 0 ? null : previous;
                if (hide is not null)
                {
                    if (snapshot is null || snapshot.ProfileSerial != hide.ProfileSerial) return;
                    snapshot = snapshot.ApplyHideResult(hide);
                    if (snapshot == previous) return;
                    WidgetPackageObserver.PolicyChanged(hide.Package);
                    store.WriteSnapshot(snapshot);
                }
                // Persist acknowledged changes before a cold catalog read can
                // time out. A later signed inventory can supersede the result.
                if (snapshot is not null && freeze is not null && snapshot.ApplyFreezeUpdate(freeze))
                    store.WriteSnapshot(snapshot);
                var visible = new HashSet<string>(StringComparer.Ordinal);
                void Render(WidgetSnapshot? priorStatuses = null)
                {
                    visible.Clear();
                    var complete = true;
                    foreach (var (id, kind) in instances)
                    {
                        try
                        {
                            new WidgetRenderer(context, id, kind, store.ReadSettings(id, kind),
                                snapshot, profile.Serial, store.PageStart(id), profile.Paused, visible).Render(manager, priorStatuses);
                        }
                        catch (Exception ex) when (AndroidRecoverableException.IsMatch(ex))
                        {
                            complete = false;
                            Log.Warn(Tag, $"Cannot update widget #{id}: {ex.GetType().Name}.");
                        }
                    }
                    _renderedProfile = complete ? profile : null;
                }

                if (profile.Serial < 0 || profile.Paused)
                {
                    _lastInventoryRead = null;
                    Render();
                    return;
                }

                var provider = ProviderTransportOptions.Enabled;
                var token = timeout.Token;
                bool ProfileChanged()
                {
                    if (WidgetProfile.Read(context) == profile) return false;
                    _lastInventoryRead = null;
                    // Queue behind the current update even when Android has not delivered the broadcast yet.
                    if (retry) _ = UpdateAsync(context.ApplicationContext ?? context, WidgetRefresh.IfStale, retry: false);
                    return true;
                }

                // Package callbacks can queue while Android freezes the process. On the first
                // page turn after idle, read while the launcher's broadcast is still active.
                var refresh = mode switch
                {
                    WidgetRefresh.Cached or WidgetRefresh.ProfileUnavailable or WidgetRefresh.SaveEditor => false,
                    WidgetRefresh.Interaction => provider && (_lastInventoryRead is null ||
                        start is not null && Environment.TickCount64 - _lastInventoryRead.Value >= 10_000),
                    _ => true
                };
                var foregroundEditor = mode is WidgetRefresh.OpenEditor or WidgetRefresh.SaveEditor;
                // A launcher updates each provider separately and may also request a resize.
                // Only coalesce launcher requests. A work event can follow a
                // successful read by milliseconds and still invalidate the result.
                var recent = _lastInventoryRead is { } last && Environment.TickCount64 - last < 1200;
                var renderedPrevious = false;
                if (refresh && (mode != WidgetRefresh.IfStale || previous is null || !recent
                                || !provider && inventory is not null))
                {
                    // Render immediately on startup and when a new instance is bound.
                    // A work event follows a state change. Do not send the launcher
                    // the old badges while loading the confirmed values.
                    if (inventory is null && mode is not (WidgetRefresh.OpenEditor or WidgetRefresh.WorkSignal))
                    {
                        Render();
                        renderedPrevious = true;
                    }
                    var packages = provider || foregroundEditor ? await Reads.RunAsync(readVersion, profile.Serial,
                        ct => WidgetAppsGateway.QueryAsync(context, ct, previous?.Apps.Select(a => a.PackageName), foregroundEditor),
                        token).ConfigureAwait(false) : null;
                    if (ProfileChanged()) return;
                    if (packages is not null)
                    {
                        snapshot = new WidgetSnapshot(profile.Serial, WidgetApp.FromPackages(packages.Apps), packages.Complete);
                        if (previous is not null && previous.Complete == snapshot.Complete &&
                            previous.Apps.SequenceEqual(snapshot.Apps)) snapshot = previous;
                        _lastInventoryRead = Environment.TickCount64;
                    }
                    else if (inventory is not null)
                        snapshot = new WidgetSnapshot(profile.Serial, WidgetApp.FromInventory(inventory, previous));
                    else if (provider && retry)
                        ScheduleRetry(context);

                    if (previous is not null && snapshot is not null && snapshot != previous)
                        RemoveObsolete(context, store, instances, previous, snapshot, packages?.Complete == true);
                }

                if (change is not null && snapshot is not null)
                {
                    var reconciled = await Reads.RunAsync(readVersion, profile.Serial, ct => ReconcileAsync(snapshot, change, ct),
                        token).ConfigureAwait(false);
                    if (ProfileChanged()) return;
                    if (reconciled.Apps.Length != snapshot.Apps.Length)
                    {
                        RemoveObsolete(context, store, instances, snapshot, reconciled, confirmed: false);
                        _lastInventoryRead = null;
                    }
                    snapshot = reconciled;
                }
                if (snapshot is not null)
                {
                    if (dashboard?.Icons is { } icons && !SaveActivityIcons(context, snapshot, icons)) return;
                    if (snapshot != previous && hide is null) store.WriteSnapshot(snapshot);
                }

                // Cold starts, profile changes, widget actions and resizes always repaint.
                if (mode == WidgetRefresh.WorkSignal && _renderedProfile == profile && snapshot == previous) return;
                var statusOnly = mode == WidgetRefresh.Cached && (change is not null || hide is not null)
                    && _renderedProfile == profile;
                if (!renderedPrevious || snapshot != previous) Render(statusOnly ? previous : null);
                if (snapshot is null || visible.Count == 0 || !refresh && widgetId < 0) return;
                var missing = snapshot.Apps.Where(a => visible.Contains(a.PackageName)
                    && !WidgetIconStore.HasIcon(context, profile.Serial, a)).ToArray();
                if (missing.Length == 0) return;
                var loaded = await Reads.RunAsync(readVersion, profile.Serial, async ct =>
                {
                    var icons = provider || foregroundEditor
                        ? await AndroidProfileCommandGateway.LoadWorkIconsAsync(
                            WidgetApp.IconRequest(missing), ct, foregroundEditor).ConfigureAwait(false)
                        : new Dictionary<string, byte[]?>(StringComparer.Ordinal);
                    // A signed inventory may arrive before the background grant.
                    // Reuse only APK resources matching its package and version.
                    var unresolved = WidgetApp.MissingVersionedIcons(missing, icons);
                    if (unresolved.Length == 0) return icons;
                    return await Task.Run(() => LoadMatchingIcons(context, profile.Serial, unresolved, icons, ct), ct)
                        .ConfigureAwait(false);
                }, token).ConfigureAwait(false);
                if (ProfileChanged()) return;
                if (!loaded.Values.Any(icon => icon is { Length: > 0 }))
                {
                    if (retry && provider) ScheduleRetry(context);
                    return;
                }
                foreach (var app in missing)
                    if (loaded.TryGetValue(app.PackageName, out var png))
                        WidgetIconStore.Save(context, profile.Serial, app, png);
                Render();
            }
            finally { Updates.Release(); }
        }
        catch (OperationCanceledException) when (!timeout.IsCancellationRequested)
        {
            // The profile event that interrupted the read has already queued a redraw.
        }
        catch (Exception exception)
        {
            // Widget delivery must not change the result of an app operation.
            Log.Warn(Tag, $"Widget update failed: {exception}");
            if (retry) ScheduleRetry(context);
        }
    }

    private static void ScheduleRetry(Context context)
    {
        if (Interlocked.Exchange(ref _retryScheduled, 1) != 0) return;
        var app = context.ApplicationContext ?? context;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                await UpdateAsync(app, WidgetRefresh.IfStale, retry: false).ConfigureAwait(false);
            }
            finally { Volatile.Write(ref _retryScheduled, 0); }
        });
    }

    private static async Task<WidgetSnapshot> ReconcileAsync(WidgetSnapshot snapshot, WidgetStatusChange change,
        CancellationToken token)
    {
        // An old callback can arrive after a second launch. Check the target and replaced sessions only.
        var original = snapshot;
        for (var i = 0; i < snapshot.Apps.Length; i++)
        {
            var app = snapshot.Apps[i];
            var target = app.PackageName == change.Package;
            if (!target && (!app.IsActive || change.ForegroundCenter is not null)) continue;
            var updated = target && change.Status is { } hint ? app.Apply(hint, change.LaunchId) : app;
            if (change.ForegroundCenter is not null || ProviderTransportOptions.Enabled)
            {
                var state = await WorkProfileLaunchPreflight.ReadPackageStateAsync(
                    change.ForegroundCenter ?? ServiceRegistry.GetRequiredService<AndroidCommandCenter>(),
                    app.PackageName, change.ForegroundCenter is null, token).ConfigureAwait(false);
                if (target && change.ForegroundCenter is not null && !state.Installed)
                    return snapshot.RemoveMissing(app.PackageName, state);
                updated = updated.Confirm(state);
            }
            if (updated == app) continue;
            if (ReferenceEquals(original, snapshot)) snapshot = snapshot with { Apps = snapshot.Apps.ToArray() };
            snapshot.Apps[i] = updated;
        }
        return snapshot;
    }

    private static void RemoveObsolete(Context context, WidgetStore store, Dictionary<int, WidgetKind> instances,
        WidgetSnapshot previous, WidgetSnapshot current, bool confirmed)
    {
        var installed = current.Apps.ToDictionary(app => app.PackageName, StringComparer.Ordinal);
        foreach (var app in previous.Apps)
            if (!installed.TryGetValue(app.PackageName, out var version) || version.VersionCode != app.VersionCode)
                WidgetIconStore.Remove(context, previous.ProfileSerial, app);

        if (!confirmed) return;
        foreach (var (id, kind) in instances)
        {
            var settings = store.ReadSettings(id, kind);
            var packages = settings.Packages.Where(installed.ContainsKey).ToArray();
            if (packages.Length != settings.Packages.Length) store.Save(id, settings with { Packages = packages });
        }
    }

    private static bool SaveActivityIcons(Context context, WidgetSnapshot snapshot, QueryAppIconsResponse icons)
    {
        var changed = false;
        foreach (var app in snapshot.Apps)
        {
            if (app.MatchingActivityIcon(icons) is not { Length: > 0 } png ||
                WidgetIconStore.HasIcon(context, snapshot.ProfileSerial, app)) continue;
            WidgetIconStore.Save(context, snapshot.ProfileSerial, app, png);
            changed = true;
        }
        return changed;
    }

    private static IReadOnlyDictionary<string, byte[]?> LoadMatchingIcons(Context context, long profileSerial,
        WidgetApp[] missing, IReadOnlyDictionary<string, byte[]?> received, CancellationToken token)
    {
        if (context.PackageManager is not { } manager) return received;
        var icons = new Dictionary<string, byte[]?>(received, StringComparer.Ordinal);
        foreach (var app in missing)
        {
            token.ThrowIfCancellationRequested();
            if (AndroidAppInventoryApi.TryLoadMatchingWidgetIcon(context, manager, app.PackageName,
                    app.VersionCode, profileSerial) is { } png)
                icons[app.PackageName] = png;
        }
        return icons;
    }
}
