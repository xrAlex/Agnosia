using Agnosia.Android.Infrastructure;
using Agnosia.Android.Receivers;
using Agnosia.Android.Services;
using Android.App.Admin;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Exception = System.Exception;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Activities;

[Activity(
    Name = "com.agnosia.app.ProxyActivity",
    Theme = "@style/Agnosia.ProxyTheme",
    Exported = false,
    ExcludeFromRecents = true,
    TaskAffinity = "",
    LaunchMode = LaunchMode.SingleTask)]
public sealed class ProxyActivity : Activity
{
    internal const string LaunchAction = "com.agnosia.app.WORK_LAUNCH";
    private const string LogTag = "AgnosiaProxyActivity";
    private const int LaunchResolveAttempts = 12;
    private const int LaunchResolveDelayMilliseconds = 120;

    private sealed record LaunchFlow(AndroidAppLaunchResult Request, Intent Source, CancellationToken Token);

    private CancellationTokenSource? _flowCts;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        AgnosiaRuntime.Initialize(this);
        StartProxyFlow(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (intent is null) return;

        CancelPendingFlow();
        Intent = intent;
        StartProxyFlow(intent);
    }

    protected override void OnDestroy()
    {
        CancelPendingFlow();
        base.OnDestroy();
    }

    private void StartProxyFlow(Intent? source)
    {
        if (source?.Action != LaunchAction || !AgnosiaUtilities.IsProfileOwner(this)
            || !AuthenticationUtility.CheckIntent(source) || !AndroidAppLaunchResult.TryRead(source, out var request)
            || string.IsNullOrWhiteSpace(request.PackageName) || request.Stage != AndroidAppLaunchStage.CommandReceived)
        {
            Log.Warn(LogTag, "Rejected invalid internal work launch.");
            SetResult(Result.Canceled);
            Finish();
            return;
        }

        _flowCts = new CancellationTokenSource();
        var flow = new LaunchFlow(request, source, _flowCts.Token);
        _ = Task.Run(() => RunProxyFlowAsync(flow));
    }

    private async Task UnhideAndLaunchAsync(LaunchFlow flow)
    {
        var request = flow.Request;
        var requestIntent = flow.Source;
        var cancellationToken = flow.Token;
        var launchResult = request;
        TemporaryPackageVisibilityTransaction? visibilityTransaction = null;
        HiddenAppSessionState? reservedSession = null;
        IDisposable? operationLease = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (AndroidSystemApi.GetDevicePolicyManager(this) is not { } policyManager)
            {
                FinishWithLaunchResult(flow,
                    launchResult.Fail(
                        AndroidAppLaunchStage.CommandReceived,
                        AndroidAppLaunchIssueKind.DevicePolicyManagerUnavailable,
                        "devicePolicyManager=missing"),
                    true);
                return;
            }

            var admin = AgnosiaUtilities.GetAdminComponent(this, typeof(AgnosiaDeviceAdminReceiver));
            if (IsSystemWorkProfileRequest(request))
            {
                Log.Info(LogTag, $"Launching system work-profile app without hidden-session monitor. package={request.PackageName}.");
                LaunchVisibleSystemPackage(flow);
                return;
            }

            operationLease = await HiddenAppSessionConcurrency
                .EnterOperationAsync(cancellationToken)
                .ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            var direct = requestIntent.GetBooleanExtra(AndroidCommandContract.ExtraLaunchWithoutIsolation, false);
            bool wasHidden;
            try
            {
                wasHidden = policyManager.IsApplicationHidden(admin, request.PackageName);
            }
            catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
            {
                FinishWithLaunchResult(flow,
                    launchResult.Fail(
                        AndroidAppLaunchStage.CommandReceived,
                        AndroidAppLaunchIssueKind.HiddenOrSuspendedPackageState,
                        $"isApplicationHidden=unavailable:{exception.GetType().Name}"),
                    true);
                return;
            }

            var awaitingHide = HiddenAppSessionMonitorService.GetPackagesAwaitingHide().Contains(request.PackageName);
            if (!WorkAppLaunchPlan.MatchesCurrentPolicy(direct, wasHidden, awaitingHide))
            {
                FinishWithLaunchResult(flow, launchResult.Fail(
                    AndroidAppLaunchStage.CommandReceived,
                    AndroidAppLaunchIssueKind.HiddenOrSuspendedPackageState,
                    "isolation_changed_before_launch",
                    "Состояние изоляции изменилось. Повторите запуск приложения."), true);
                return;
            }

            if (!direct)
            {
                var preflight = HiddenAppLaunchPreflight.RequireUsageAccess(
                    launchResult, AndroidUsageStatsAccessApi.HasAccess(this, LogTag, false));
                if (!preflight.CanProceed)
                {
                    FinishWithLaunchResult(flow, preflight.LaunchResult, true);
                    return;
                }

                reservedSession = HiddenAppSessionMonitorService.ReserveLaunchSession(
                    this, request.PackageName, request.DisplayName, TaskId, preflight.LaunchResult,
                    AndroidIntentExtras.ReadParentFrozenCallback(requestIntent),
                    AndroidIntentExtras.ReadParentCallbackLaunchId(requestIntent));
            }
            visibilityTransaction = new TemporaryPackageVisibilityTransaction(wasHidden);
            if (wasHidden)
            {
                if (!AndroidPolicyApi.TrySetApplicationHidden(
                        policyManager,
                        admin,
                        request.PackageName,
                        false,
                        LogTag,
                        out var error))
                {
                    HiddenAppSessionMonitorService.CancelReservedLaunch(reservedSession!.SessionId);
                    reservedSession = null;
                    FinishWithLaunchResult(flow,
                        launchResult.Fail(
                            AndroidAppLaunchStage.CommandReceived,
                            AndroidAppLaunchIssueKind.HiddenOrSuspendedPackageState,
                            "setApplicationHidden=false failed",
                            error),
                        true);
                    return;
                }

                visibilityTransaction.MarkPackageUnhidden();
                launchResult = launchResult.WithStage(AndroidAppLaunchStage.PackageUnhidden);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (TryGetPackageLaunchBlockIssue(policyManager, admin, request.PackageName, out var blockDetail) is
                { } blockIssue)
            {
                var failedResult = launchResult.Fail(
                    AndroidAppLaunchStage.PackageUnhidden,
                    blockIssue,
                    blockDetail);
                failedResult = TryHideImmediately(
                    request,
                    "package_blocked",
                    failedResult,
                    visibilityTransaction,
                    reservedSession);
                FinishWithLaunchResult(flow, failedResult, true);
                return;
            }

            if (PackageManager is null)
            {
                var failedResult = launchResult.Fail(
                    AndroidAppLaunchStage.PackageUnhidden,
                    AndroidAppLaunchIssueKind.PackageManagerUnavailable,
                    "packageManager=missing");
                failedResult = TryHideImmediately(
                    request,
                    "package_manager_missing",
                    failedResult,
                    visibilityTransaction,
                    reservedSession);
                FinishWithLaunchResult(flow, failedResult, true);
                return;
            }

            await RefreshLockdownForUnhiddenPackageAsync(policyManager, admin, request.PackageName, cancellationToken)
                .ConfigureAwait(false);

            Intent? launchIntent = null;
            for (var attempt = 0; attempt < LaunchResolveAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                launchIntent = CreateLaunchIntent(request);
                if (launchIntent is not null) break;

                await Task.Delay(LaunchResolveDelayMilliseconds, cancellationToken).ConfigureAwait(false);
            }

            if (launchIntent is null)
            {
                var issue = TryGetPackageLaunchBlockIssue(policyManager, admin, request.PackageName, out blockDetail)
                            ?? AndroidAppLaunchIssueKind.MissingLauncherActivity;
                var failedResult = launchResult.Fail(
                    AndroidAppLaunchStage.PackageUnhidden,
                    issue,
                    blockDetail ?? "launchIntent=null");
                failedResult = TryHideImmediately(
                    request,
                    "launch_intent_missing",
                    failedResult,
                    visibilityTransaction,
                    reservedSession);
                FinishWithLaunchResult(flow, failedResult, true);
                return;
            }

            launchResult = launchResult.WithStage(
                AndroidAppLaunchStage.LaunchIntentResolved,
                $"component={launchIntent.Component?.FlattenToShortString() ?? "<none>"}");
            Log.Debug(
                LogTag,
                $"Resolved launch intent for {request.PackageName}. component={launchIntent.Component?.FlattenToShortString() ?? "<none>"}, flags={launchIntent.Flags}.");

            var resultToStart = launchResult;
            var launchCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RunOnUiThread(() =>
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    StartActivity(launchIntent);
                    var startedResult = resultToStart.WithStage(AndroidAppLaunchStage.StartActivityAttempted);
                    Log.Debug(
                        LogTag,
                        $"StartActivity returned for {request.PackageName}. component={launchIntent.Component?.FlattenToShortString() ?? "<none>"}, flags={launchIntent.Flags}, proxyTaskId={TaskId}.");
                    if (reservedSession is not null)
                    {
                        Log.Debug(LogTag, $"Starting hidden-session monitor for {request.PackageName}, taskId={TaskId}.");
                        var sessionToStart = reservedSession with { LaunchResult = startedResult };
                        if (!HiddenAppSessionMonitorService.StartMonitoring(this, sessionToStart))
                            throw new InvalidOperationException(
                                $"Android did not accept the hidden-session monitor for {request.PackageName}.");
                    }
                    visibilityTransaction.Commit();
                    FinishWithLaunchResult(flow, startedResult, false);
                }
                catch (System.OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    launchCompletion.TrySetCanceled(cancellationToken);
                }
                catch (ActivityNotFoundException exception)
                {
                    var failedResult = resultToStart.Fail(
                        AndroidAppLaunchStage.StartActivityFailedWithException,
                        AndroidAppLaunchIssueKind.MissingLauncherActivity,
                        exception.ToString());
                    failedResult = TryHideImmediately(
                        request,
                        "activity_not_found",
                        failedResult,
                        visibilityTransaction,
                        reservedSession);
                    FinishWithLaunchResult(flow, failedResult, true);
                }
                catch (Exception exception)
                {
                    Log.Error(LogTag, $"Failed to launch {request.PackageName}: {exception}");
                    var failedResult = resultToStart.Fail(
                        AndroidAppLaunchStage.StartActivityFailedWithException,
                        AndroidAppLaunchResult.ClassifyStartActivityException(exception),
                        exception.ToString());
                    failedResult = TryHideImmediately(
                        request,
                        "launch_failed",
                        failedResult,
                        visibilityTransaction,
                        reservedSession);
                    FinishWithLaunchResult(flow, failedResult, true);
                }
                finally
                {
                    launchCompletion.TrySetResult();
                }
            });
            await launchCompletion.Task.ConfigureAwait(false);
        }
        catch (System.OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var cancelled = TryHideImmediately(request, "proxy_flow_cancelled", CancelledResult(launchResult),
                visibilityTransaction, reservedSession);
            FinishWithLaunchResult(flow, cancelled, false);
        }
        catch (Exception exception)
        {
            Log.Error(LogTag, $"Proxy flow failed for {request.PackageName}: {exception}");
            var failedResult = launchResult.Fail(
                AndroidAppLaunchStage.CommandReceived,
                AndroidAppLaunchResult.ClassifyStartActivityException(exception),
                exception.ToString(),
                $"Android не смог подготовить {request.DisplayName} к запуску.");
            failedResult = TryHideImmediately(
                request,
                "proxy_flow_failed",
                failedResult,
                visibilityTransaction,
                reservedSession);
            FinishWithLaunchResult(flow, failedResult, true);
        }
        finally
        {
            operationLease?.Dispose();
        }
    }

    private void LaunchVisibleSystemPackage(LaunchFlow flow)
    {
        var request = flow.Request;
        var launchIntent = CreateLaunchIntent(request);
        if (launchIntent is null)
        {
            FinishWithLaunchResult(flow,
                flow.Request.Fail(
                    AndroidAppLaunchStage.CommandReceived,
                    AndroidAppLaunchIssueKind.MissingLauncherActivity,
                    "system_work_app_launchIntent=null"),
                true);
            return;
        }

        RunOnUiThread(() =>
        {
            if (flow.Token.IsCancellationRequested)
            {
                FinishWithLaunchResult(flow, CancelledResult(flow.Request), false);
                return;
            }
            try
            {
                StartActivity(launchIntent);
                FinishWithLaunchResult(flow,
                    flow.Request.WithStage(
                        AndroidAppLaunchStage.StartActivityAttempted,
                        "system_work_app_direct_launch"),
                    false);
            }
            catch (Exception exception)
            {
                FinishWithLaunchResult(flow,
                    flow.Request.Fail(
                        AndroidAppLaunchStage.StartActivityFailedWithException,
                        AndroidAppLaunchResult.ClassifyStartActivityException(exception),
                        exception.ToString()),
                    true);
            }
        });
    }

    private async Task RunProxyFlowAsync(LaunchFlow flow)
    {
        try
        {
            await UnhideAndLaunchAsync(flow).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Log.Error(LogTag, $"Background proxy operation failed: {exception}");
            ShowErrorAndFinish(flow, $"Android не смог подготовить {flow.Request.DisplayName} к запуску.");
        }
    }

    private void CancelPendingFlow()
    {
        _flowCts?.Cancel();
        _flowCts?.Dispose();
        _flowCts = null;
    }

    private Intent? CreateLaunchIntent(AndroidAppLaunchResult request)
    {
        // Resolve in the work profile after unfreezing. An update may have renamed the entry point.
        var launchIntent = PackageManager?.GetLaunchIntentForPackage(request.PackageName);
        if (launchIntent is null) return null;

        const ActivityFlags flagsToClear = ActivityFlags.NoAnimation;
        launchIntent.SetFlags(launchIntent.Flags & ~flagsToClear);
        launchIntent.AddFlags(
            ActivityFlags.NewTask
            | ActivityFlags.ResetTaskIfNeeded
            | ActivityFlags.ClearTop
            | ActivityFlags.SingleTop);
        return launchIntent;
    }

    private AndroidAppLaunchResult TryHideImmediately(
        AndroidAppLaunchResult request,
        string reason,
        AndroidAppLaunchResult launchResult,
        TemporaryPackageVisibilityTransaction? visibilityTransaction,
        HiddenAppSessionState? reservedSession)
    {
        if (visibilityTransaction?.RollbackRequired != true)
        {
            if (reservedSession is not null)
                HiddenAppSessionMonitorService.CancelReservedLaunch(reservedSession.SessionId);
            return launchResult;
        }

        var hiddenConfirmed = false;
        try
        {
            if (AgnosiaUtilities.IsProfileOwner(this)
                && AndroidSystemApi.GetDevicePolicyManager(this) is { } policyManager
                && !IsSystemWorkProfileRequest(request))
            {
                var admin = AgnosiaUtilities.GetAdminComponent(this, typeof(AgnosiaDeviceAdminReceiver));
                if (AndroidPolicyApi.TrySetApplicationHidden(
                        policyManager,
                        admin,
                        request.PackageName,
                        true,
                        LogTag,
                        out _))
                {
                    Log.Info(LogTag, $"App {request.PackageName} hidden again directly. reason={reason}");
                    visibilityTransaction.Commit();
                    hiddenConfirmed = true;
                    launchResult = launchResult.WithStage(
                        AndroidAppLaunchStage.PackageRehidden,
                        $"proxy_fallback:{reason}");
                    launchResult.Log(LogTag);
                    Log.Debug(
                        LogTag,
                        $"Personal launch transaction will roll back VPN after fallback re-hide for {request.PackageName}.");
                }
            }
        }
        catch (Exception exception)
        {
            Log.Warn(LogTag, $"Fallback re-hide for {request.PackageName} failed: {exception}");
        }

        if (reservedSession is not null)
        {
            HiddenAppSessionMonitorService.CompleteReservedLaunch(
                this,
                reservedSession.SessionId,
                reason,
                hiddenConfirmed);
        }

        return launchResult;
    }

    private async Task RefreshLockdownForUnhiddenPackageAsync(
        DevicePolicyManager policyManager,
        ComponentName admin,
        string packageName,
        CancellationToken cancellationToken)
    {
        if (!LockdownSettingsStore.IsEnabled()) return;
        if (IsLockdownBlockedPackage(packageName)) return;
        if (!await WaitForPackageVisibleToVpnPolicyAsync(packageName, cancellationToken).ConfigureAwait(false)) return;

        cancellationToken.ThrowIfCancellationRequested();
        var result = LockdownVpnController.RefreshPolicy(this, policyManager, admin);
        if (!result.Succeeded)
            Log.Warn(LogTag, $"Lockdown policy refresh after unhide failed for {packageName}: {result.Message}");
    }

    private static bool IsLockdownBlockedPackage(string packageName)
    {
        var blockedPackages = LockdownSettingsStore.LoadBlockedPackages();
        return blockedPackages.Contains(packageName, StringComparer.Ordinal);
    }

    private async Task<bool> WaitForPackageVisibleToVpnPolicyAsync(string packageName, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < LaunchResolveAttempts; attempt++)
        {
            if (IsPackageVisibleToVpnPolicy(packageName)) return true;
            await Task.Delay(LaunchResolveDelayMilliseconds, cancellationToken).ConfigureAwait(false);
        }

        Log.Warn(
            LogTag,
            $"Lockdown policy refresh skipped because package is not visible after unhide. package={packageName}.");
        return false;
    }

    private bool IsPackageVisibleToVpnPolicy(string packageName)
    {
        try
        {
            var packageInfo = PackageManager?.GetPackageInfo(packageName, PackageInfoFlags.MatchDisabledComponents);
            return packageInfo?.ApplicationInfo is { } appInfo
                   && (appInfo.Flags & ApplicationInfoFlags.Installed) != 0;
        }
        catch (Exception exception) when (exception is PackageManager.NameNotFoundException
                                          || AndroidRecoverableException.IsMatch(exception))
        {
            return false;
        }
    }

    private void ShowErrorAndFinish(LaunchFlow flow, string message)
    {
        Log.Warn(LogTag,
            $"Finishing proxy flow with error. package={flow.Request.PackageName}, message={message}");
        RunOnUiThread(() =>
        {
            if (flow.Token.IsCancellationRequested) return;
            Toast.MakeText(this, message, ToastLength.Long)?.Show();
            Finish();
        });
    }

    private static AndroidAppLaunchResult CancelledResult(AndroidAppLaunchResult result) =>
        result.Fail(result.Stage, AndroidAppLaunchIssueKind.StartActivityException,
            "proxy_flow_cancelled", "Запуск приложения отменён.");

    private bool IsSystemWorkProfileRequest(AndroidAppLaunchResult request)
    {
        return AndroidWorkProfilePackageClassifier.IsSystemPackage(PackageManager, request.PackageName);
    }

    private void FinishWithLaunchResult(LaunchFlow flow, AndroidAppLaunchResult result, bool showToast)
    {
        result.Log(LogTag);

        if (Looper.MainLooper?.IsCurrentThread == true)
        {
            FinishCore();
            return;
        }

        RunOnUiThread(FinishCore);
        return;

        void FinishCore()
        {
            if (AgnosiaUtilities.IsProfileOwner(this))
                AndroidWorkLaunchAcknowledgement.SendResult(this, flow.Source, result.ToOperationResult());
            // The original sender still needs its acknowledgement, but only the current launch owns the UI.
            if (flow.Token.IsCancellationRequested) return;
            if (showToast || !result.Succeeded) Toast.MakeText(this, result.Message, ToastLength.Long)?.Show();

            SetResult(result.Succeeded ? Result.Ok : Result.Canceled, result.ToIntent());
            Finish();
        }
    }

    private static AndroidAppLaunchIssueKind? TryGetPackageLaunchBlockIssue(
        DevicePolicyManager policyManager,
        ComponentName admin,
        string packageName,
        out string? detail)
    {
        try
        {
            if (policyManager.IsApplicationHidden(admin, packageName))
            {
                detail = "packageHidden=true";
                return AndroidAppLaunchIssueKind.HiddenOrSuspendedPackageState;
            }

            if (policyManager.IsPackageSuspended(admin, packageName))
            {
                detail = "packageSuspended=true";
                return AndroidAppLaunchIssueKind.HiddenOrSuspendedPackageState;
            }
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            detail = $"packageState=unavailable:{exception.GetType().Name}";
            return null;
        }

        detail = null;
        return null;
    }
}
