using Agnosia.Android.Commands.Transports;
using Agnosia.Android.Infrastructure;
using Agnosia.Android.Receivers;
using Agnosia.Android.Services;
using Agnosia.Models;
using Android.App.Admin;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.OS;
using Exception = System.Exception;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Activities;

[Activity(
    Name = "com.agnosia.app.ProxyActivity",
    Theme = "@style/Agnosia.ProxyTheme",
    Exported = true,
    ExcludeFromRecents = true,
    TaskAffinity = "",
    LaunchMode = LaunchMode.SingleTask)]
[IntentFilter(
[
    AgnosiaActions.LaunchAppProxy
], Categories = [Intent.CategoryDefault])]
public sealed class ProxyActivity : Activity
{
    private const string LogTag = "AgnosiaProxyActivity";
    private const int LaunchResolveAttempts = 12;
    private const int LaunchResolveDelayMilliseconds = 120;

    private sealed record LaunchFlow(
        HiddenAppLaunchRequest Request,
        Intent? Source,
        AndroidAppLaunchResult InitialResult,
        CancellationToken Token,
        StandaloneActivityCommandHost Commands);

    private CancellationTokenSource? _flowCts;
    private LaunchFlow? _activeFlow;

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

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        Log.Debug(
            LogTag,
            $"Proxy activity result received. requestCode={requestCode}, result={resultCode}, activePackage={_activeFlow?.Request.PackageName ?? "<none>"}, hasData={data is not null}.");
        _activeFlow?.Commands.OnActivityResult(requestCode, resultCode, data);
    }

    private void StartProxyFlow(Intent? source)
    {
        var accepted = HiddenAppShortcutManager.TryGetLaunchRequest(source, out var request);
        var initialResult = AndroidAppLaunchResult.TryRead(source, out var existingResult)
            ? existingResult
            : AndroidAppLaunchResult.CommandReceived(request.PackageName, request.DisplayName);
        _flowCts = new CancellationTokenSource();
        var token = _flowCts.Token;
        var flow = new LaunchFlow(request, source,
            accepted ? initialResult.WithDisplayName(request.DisplayName) : initialResult,
            token, new StandaloneActivityCommandHost(this, () => token));
        _activeFlow = flow;
        if (!accepted)
        {
            Log.Warn(LogTag, $"Proxy launch request rejected. action={source?.Action ?? "<none>"}.");
            FinishWithLaunchResult(flow,
                initialResult.Fail(
                    AndroidAppLaunchStage.CommandReceived,
                    AndroidAppLaunchIssueKind.InvalidRequest,
                    "proxy_request_rejected"),
                false);
            return;
        }

        Log.Debug(
            LogTag,
            $"Proxy launch request accepted. package={request.PackageName}, targetActivity={request.TargetActivity ?? "<none>"}, displayName={request.DisplayName}.");
        _ = Task.Run(() => RunProxyFlowAsync(flow));
    }

    private async Task UnhideAndLaunchAsync(LaunchFlow flow)
    {
        var request = flow.Request;
        var requestIntent = flow.Source;
        var cancellationToken = flow.Token;
        var launchResult = flow.InitialResult;
        TemporaryPackageVisibilityTransaction? visibilityTransaction = null;
        HiddenAppSessionState? reservedSession = null;
        IDisposable? operationLease = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!AgnosiaUtilities.IsProfileOwner(this))
            {
                await PrepareVpnIfNeededAndForwardAsync(flow).ConfigureAwait(false);
                return;
            }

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
            var direct = requestIntent?.GetBooleanExtra(AndroidCommandContract.ExtraLaunchWithoutIsolation, false) == true;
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

    private async Task PrepareVpnIfNeededAndForwardAsync(LaunchFlow flow)
    {
        var request = flow.Request;
        var cancellationToken = flow.Token;
        try
        {
            if (WorkProfileLaunchPreflight.TryCreateFailure(this, flow.InitialResult) is { } preflightFailure)
            {
                preflightFailure.Log(LogTag);
                FinishWithLaunchResult(flow, preflightFailure, true);
                return;
            }

            var isSystem = IsSystemWorkProfileRequest(request);
            var plan = isSystem
                ? WorkAppLaunchPlan.Direct
                : await WorkProfileLaunchPreflight.ReadLaunchPlanAsync(
                    ServiceRegistry.GetRequiredService<AndroidCommandCenter>().WithActivityTransport(
                        new ActivityCommandTransport(new AndroidActivityCommandGateway(() => flow.Commands))),
                    request.PackageName, cancellationToken).ConfigureAwait(false);
            if (!plan.Result.Succeeded)
            {
                FinishForwardedLaunch(flow, plan.Result);
                return;
            }
            if (!plan.Isolated)
            {
                Log.Debug(LogTag, $"Shortcut launch without isolation or VPN Guard for {request.PackageName}.");
                var directResult = await ForwardLaunchToManagedProfileAsync(
                        request,
                        isolated: false,
                        launchId: Guid.NewGuid().ToString("N"),
                        cancellationToken)
                    .ConfigureAwait(false);
                FinishForwardedLaunch(flow, directResult);
                return;
            }

            var vpnRestoreOwnershipCoordinator =
                ServiceRegistry.GetRequiredService<VpnRestoreOwnershipCoordinator>();
            var launchResult = await vpnRestoreOwnershipCoordinator.ExecuteLaunchAsync(
                    request.PackageName,
                    (scope, token) => WorkLaunchVpnTransaction.ExecuteAsync(
                        _ => Task.FromResult(AndroidVpnAutomationApi.CheckRestoreBeforeTakeover(this)),
                        takeoverToken => PrepareShortcutVpnTakeoverAsync(flow, scope, takeoverToken),
                        launchToken => ForwardLaunchToManagedProfileAfterPreflightAsync(flow, scope, launchToken),
                        scope.RollbackAsync,
                        () => scope.AcquiredRestoreObligation,
                        token),
                    () => WorkAppFrozenHandler.RollbackFailedWorkLaunchAsync(
                        this,
                        $"shortcut_launch_rollback:{request.PackageName}",
                        LogTag),
                    cancellationToken)
                .ConfigureAwait(false);
            FinishForwardedLaunch(flow, launchResult);
        }
        catch (System.OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Log.Debug(
                LogTag,
                $"Shortcut launch flow canceled because the proxy activity is finishing. package={request.PackageName}.");
        }
        catch (Exception exception)
        {
            Log.Error(LogTag, $"Failed to launch work app from shortcut: {exception}");
            ShowErrorAndFinish(flow, "Не удалось запустить приложение по ярлыку Agnosia.");
        }
    }

    private async Task<WorkLaunchVpnTakeoverResult> PrepareShortcutVpnTakeoverAsync(
        LaunchFlow flow,
        VpnRestoreLaunchScope scope,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var storage = ServiceRegistry.GetRequiredService<LocalStorageManager>();
        if (scope.HasInheritedRestoreObligation)
        {
            Log.Info(LogTag, "Shortcut launch inherited VPN restore ownership.");
            return WorkLaunchVpnTakeoverResult.NotRequired(
                OperationResult.Success("VPN уже отключен предыдущей сессией Agnosia."));
        }

        if (!storage.GetBoolean(StorageKeys.DisableVpnBeforeWorkLaunch))
        {
            Log.Debug(LogTag, "Disable-VPN-before-shortcut-launch is disabled in settings.");
            return WorkLaunchVpnTakeoverResult.NotRequired(OperationResult.Success(string.Empty));
        }

        Log.Info(LogTag, $"VPN Guard is enabled for shortcut launch. package={flow.Request.PackageName}.");
        if (!PersonalVpnPresence.IsActive(this))
        {
            Log.Info(LogTag, "Shortcut launch: no active VPN detected.");
            return WorkLaunchVpnTakeoverResult.NotRequired(OperationResult.Success(string.Empty));
        }

        if (storage.VpnAutoRestoreEnabled) scope.MarkRestoreRequired();
        var prepareIntent = VpnService.Prepare(this);
        if (prepareIntent is not null)
        {
            Log.Info(LogTag, "Shortcut launch: Android confirmation is required for VPN control.");
            var consent = await flow.Commands.RequestConsentAsync(prepareIntent, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (consent.ResultCode != Result.Ok)
                return WorkLaunchVpnTakeoverResult.Acquired(
                    OperationResult.Failure("Android не выдал Agnosia временное управление VPN."));
        }

        if (!PersonalVpnPresence.IsActive(this))
        {
            if (scope.AcquiredRestoreObligation) OverlayVpnService.ShowOverlay(this);
            Log.Debug(LogTag, "Shortcut launch: active VPN was cleared while preparing VPN control.");
            return WorkLaunchVpnTakeoverResult.Acquired(OperationResult.Success("VPN отключен."));
        }

        var vpnDisconnectBaseline = AndroidVpnApi.GetVisibleVpnNetworkHandles(this);
        var result = await TransientVpnDisconnectService.DisconnectPreparedVpnAsync(this, cancellationToken)
            .ConfigureAwait(false);
        if (!result.Succeeded)
            return WorkLaunchVpnTakeoverResult.Acquired(result);

        if (AndroidVpnApi.IsVpnActive(this, vpnDisconnectBaseline))
            return WorkLaunchVpnTakeoverResult.Acquired(
                OperationResult.Failure(
                    "VPN все еще активен в личном профиле. Сторонний клиент мог сразу подключиться снова."));

        if (scope.AcquiredRestoreObligation) OverlayVpnService.ShowOverlay(this);
        return WorkLaunchVpnTakeoverResult.Acquired(OperationResult.Success("VPN отключен."));
    }

    private Task<OperationResult> ForwardLaunchToManagedProfileAfterPreflightAsync(
        LaunchFlow flow,
        VpnRestoreLaunchScope scope,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var failure = WorkProfileLaunchPreflight.TryCreateFailure(this, flow.InitialResult);
        return failure is null
            ? ForwardLaunchToManagedProfileAsync(flow.Request, isolated: true, scope.LaunchId, cancellationToken,
                scope.MarkLaunchDispatched)
            : Task.FromResult(failure.ToOperationResult());
    }

    private void LaunchVisibleSystemPackage(LaunchFlow flow)
    {
        var request = flow.Request;
        var launchIntent = CreateLaunchIntent(request);
        if (launchIntent is null)
        {
            FinishWithLaunchResult(flow,
                flow.InitialResult.Fail(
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
                FinishWithLaunchResult(flow, CancelledResult(flow.InitialResult), false);
                return;
            }
            try
            {
                StartActivity(launchIntent);
                FinishWithLaunchResult(flow,
                    flow.InitialResult.WithStage(
                        AndroidAppLaunchStage.StartActivityAttempted,
                        "system_work_app_direct_launch"),
                    false);
            }
            catch (Exception exception)
            {
                FinishWithLaunchResult(flow,
                    flow.InitialResult.Fail(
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

    private async Task<OperationResult> ForwardLaunchToManagedProfileAsync(
        HiddenAppLaunchRequest request,
        bool isolated,
        string? launchId,
        CancellationToken cancellationToken,
        Action? beforeStart = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        launchId ??= Guid.NewGuid().ToString("N");

        var proxyIntent = HiddenAppShortcutManager.CreateInternalLaunchIntent(
            request.PackageName,
            request.TargetActivity,
            request.DisplayName);
        proxyIntent.PutExtra(AndroidCommandContract.ExtraIsSystem, IsSystemWorkProfileRequest(request));
        proxyIntent.PutExtra(AndroidCommandContract.ExtraLaunchWithoutIsolation, !isolated);
        if (isolated)
        {
            if (string.IsNullOrWhiteSpace(launchId))
                return OperationResult.Failure("Agnosia не создала идентификатор восстановления VPN.");
            proxyIntent.PutExtra(
                AndroidCommandContract.ExtraParentFrozenCallback,
                AgnosiaPendingIntentFactory.CreateWorkAppFrozenBroadcastPendingIntent(
                    this,
                    typeof(WorkAppFrozenReceiver),
                    request.PackageName,
                    launchId));
        }
        proxyIntent.PutExtra(AndroidCommandContract.ExtraCallbackLaunchId, launchId);
        AgnosiaUtilities.TransferIntentToProfile(this, proxyIntent);

        var dispatch = new QueuedWorkLaunch(RunOnUiThread, () =>
        {
            beforeStart?.Invoke();
            StartActivity(proxyIntent);
        }, cancellationToken);
        try
        {
            // Flow cancellation can withdraw the UI action, but must not unregister an in-flight acknowledgement.
            return await AndroidWorkLaunchAcknowledgement.SendAndWaitAsync(this, proxyIntent,
                request.PackageName, launchId, dispatch.SendAsync, CancellationToken.None).ConfigureAwait(false);
        }
        catch (WorkLaunchUnconfirmedException) when (dispatch.TryWithdraw())
        {
            return OperationResult.Failure("Android не успел отправить команду запуска.");
        }
    }

    private void FinishForwardedLaunch(LaunchFlow flow, OperationResult result)
    {
        if (result.Succeeded)
        {
            RunOnUiThread(() =>
            {
                if (!flow.Token.IsCancellationRequested) Finish();
            });
            return;
        }

        ShowErrorAndFinish(flow, result.Message);
    }

    private void CancelPendingFlow()
    {
        _activeFlow = null;
        _flowCts?.Cancel();
        _flowCts?.Dispose();
        _flowCts = null;
    }

    private Intent? CreateLaunchIntent(HiddenAppLaunchRequest request)
    {
        var launchIntent = PackageManager?.GetLaunchIntentForPackage(request.PackageName);
        if (launchIntent is null) return null;

        if (!string.IsNullOrWhiteSpace(request.TargetActivity))
            launchIntent.SetComponent(new ComponentName(request.PackageName, request.TargetActivity));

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
        HiddenAppLaunchRequest request,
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

    private bool IsSystemWorkProfileRequest(HiddenAppLaunchRequest request)
    {
        return request.IsSystem
               || AndroidWorkProfilePackageClassifier.IsSystemPackage(PackageManager, request.PackageName);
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
            // The original sender still needs its acknowledgement, but a newer shortcut owns the UI.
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
