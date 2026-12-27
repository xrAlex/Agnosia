using Agnosia.Models;

namespace Agnosia.ViewModels;

public partial class DashboardWorkspaceViewModel
{
    private CancellationTokenSource? _backgroundRiskChecks;

    public void HandlePackageInventoryChanged()
    {
        _ = InvokeOnUiThreadActionAsync(() =>
        {
            if (!_initialized || !IsDashboardVisible || !IsRiskEngineModuleEnabled || _lastProfileSnapshot is null) return;
            if (IsBusy || _isOperationInProgress || IsDashboardRefreshing)
            {
                _workAppRefreshPending = true;
                return;
            }
            StartInventoryLoad(_lastProfileSnapshot, showProgress: false);
        }).AsTask();
    }

    private void CancelBackgroundRiskChecks()
    {
        var previous = _backgroundRiskChecks;
        _backgroundRiskChecks = null;
        previous?.Cancel();
    }

    private void StartBackgroundRiskChecks()
    {
        CancelBackgroundRiskChecks();
        if (!IsRiskEngineModuleEnabled || IsAppControlWindowOpen) return;

        // Never keep an APK or an icon in the queue. The profile and installation
        // identify the work, even when both profiles contain the same package.
        var pending = _personalApps.Concat(_workApps)
            .Where(app => app.ShowRiskSection && (app.Profile == ProfileKind.Personal || WorkProfileAvailable) &&
                app.Snapshot is { PermissionRiskAvailable: true,
                    PrivacyReport: { InstallationId.Length: > 0, CheckingInProfile: false } report } &&
                report.NeedsCodeCheck)
            .Select(app => (Key: new AppItemKey(app.Profile, app.PackageName),
                Revision: app.Snapshot.PrivacyReport!.InstallationId))
            .ToArray();
        if (pending.Length == 0) return;

        _backgroundRiskChecks = new CancellationTokenSource();
        _ = CheckPendingAppsAsync(pending, _backgroundRiskChecks);
    }

    private async Task CheckPendingAppsAsync((AppItemKey Key, string Revision)[] pending,
        CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            // Let the initial list render. One scan at a time bounds memory across both profiles.
            await Task.Delay(400, token).ConfigureAwait(false);
            var queue = new Queue<(AppItemKey Key, string Revision)>(pending);
            while (queue.TryDequeue(out var request))
            {
                var (key, revision) = request;
                token.ThrowIfCancellationRequested();
                var snapshot = await InvokeOnUiThreadFuncAsync(() =>
                    CurrentItem(key, revision)?.Snapshot).ConfigureAwait(false);
                if (snapshot is null) continue;

                AppSnapshot? result;
                try
                {
                    result = await _dashboardService.LoadBackgroundAppRiskAsync(snapshot, token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    token.ThrowIfCancellationRequested();
                    // A package can disappear or its profile can become unavailable mid-scan.
                    result = null;
                }

                token.ThrowIfCancellationRequested();
                if (result is { IsSystem: false, PermissionRiskAvailable: true, PrivacyReport: { } report }
                    && result.Profile == snapshot.Profile && result.PackageName == snapshot.PackageName &&
                    report.InstallationId == revision)
                {
                    await InvokeOnUiThreadActionAsync(() =>
                    {
                        if (CurrentItem(key, revision) is not { } item) return;
                        item.ApplySnapshot(item.Snapshot.WithPermissionRiskFrom(result));
                        NotifyRiskMetricsChanged();
                    }).ConfigureAwait(false);
                    if (report is { CheckingInProfile: false, Coverage.HasMore: true } &&
                        report.Coverage != snapshot.PrivacyReport?.Coverage)
                        queue.Enqueue(request);
                }
                // Leave room for icons and interactive requests in the provider replay window.
                await Task.Delay(snapshot.Profile == ProfileKind.Work ? 400 : 120, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            await InvokeOnUiThreadActionAsync(() =>
            {
                if (ReferenceEquals(cancellation, _backgroundRiskChecks)) _backgroundRiskChecks = null;
                cancellation.Dispose();
            }).ConfigureAwait(false);
        }

        AppItemViewModel? CurrentItem(AppItemKey key, string revision) =>
            !token.IsCancellationRequested && ReferenceEquals(_backgroundRiskChecks, cancellation) &&
            _appItemCache.TryGetValue(key, out var app) && app.ShowRiskSection && !app.IsRiskRefreshing &&
            app.Snapshot.PrivacyReport?.InstallationId == revision ? app : null;
    }
}
