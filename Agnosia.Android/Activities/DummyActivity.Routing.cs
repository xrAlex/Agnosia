using Agnosia.Android.Infrastructure;
using Android.Content;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Activities;

public sealed partial class DummyActivity
{
    private void HandleAction()
    {
        var action = Intent?.Action;
        if (string.IsNullOrWhiteSpace(action))
        {
            Finish();
            return;
        }

        if (string.Equals(action, AgnosiaActions.PackageInstallerCallback, StringComparison.Ordinal))
        {
            HandlePackageInstallerCallback(Intent);
            return;
        }

        Log.Debug(LogTag, $"Handling signed action={action}, isProfileOwner={_isProfileOwner}.");
        var hasAuthenticatedIntent = AuthenticationUtility.CheckIntent(Intent, out var authenticationFailure);
        if (!hasAuthenticatedIntent)
        {
            Log.Warn(LogTag,
                $"Rejected signed action={action}: authentication check failed. reason={authenticationFailure}; isProfileOwner={_isProfileOwner}.");
            Finish();
            return;
        }

        if (hasAuthenticatedIntent && !TryCaptureAuthenticatedCommand(action))
        {
            Log.Warn(LogTag, $"Rejected signed action={action}: command identity is invalid.");
            Finish();
            return;
        }

        try
        {
            if (_isProfileOwner && action == AgnosiaActions.QueryWidgetApps)
                Widgets.WidgetProfileSignal.Register(this, Intent?.Extras);
            switch (action)
            {
                case AgnosiaActions.ConnectCommandProvider:
                    ActionConnectCommandProvider();
                    break;
                case AgnosiaActions.ProfilePing:
                    if (Intent?.GetBooleanExtra(ProviderCommandProtocol.BootstrapExtra, false) == true)
                        ActionConnectCommandProvider();
                    else
                        RunCommandCenterAction(AndroidCommandKind.ProfilePing, "Android не смог проверить рабочий профиль.");
                    break;
                case AgnosiaActions.QueryApps:
                    RunCommandCenterAction(AndroidCommandKind.QueryApps, "Android не смог получить список приложений.");
                    break;
                case AgnosiaActions.QueryWidgetApps:
                    RunCommandCenterAction(AndroidCommandKind.QueryWidgetApps, "Не удалось обновить приложения виджета.");
                    break;
                case AgnosiaActions.QueryAppIcon:
                    RunCommandCenterAction(AndroidCommandKind.QueryAppIcon, "Android не смог получить иконку приложения.");
                    break;
                case AgnosiaActions.QueryAppIcons:
                    RunCommandCenterAction(AndroidCommandKind.QueryAppIcons, "Android не смог получить иконки приложений.");
                    break;
                case AgnosiaActions.QueryLogs:
                    RunCommandCenterAction(AndroidCommandKind.QueryLogs, "Android не смог получить журнал.");
                    break;
                case AgnosiaActions.ClearLogs:
                    RunCommandCenterAction(AndroidCommandKind.ClearLogs, "Android не смог очистить журнал.");
                    break;
                case AgnosiaActions.QueryCrossProfilePackages:
                    RunCommandCenterAction(AndroidCommandKind.QueryCrossProfilePackages, "Android не смог получить список межпрофильных пакетов.");
                    break;
                case AgnosiaActions.QueryPermissions:
                    RunCommandCenterAction(AndroidCommandKind.QueryPermissions, "Android не смог получить разрешения.");
                    break;
                case AgnosiaActions.QueryUsageStatsAccess:
                    RunCommandCenterAction(AndroidCommandKind.QueryPermissions, "Android не смог проверить доступ к истории использования.");
                    break;
                case AgnosiaActions.RequestUsageStatsAccess:
                    ActionRequestUsageStatsAccess();
                    break;
                case AgnosiaActions.QueryPackageInstallAccess:
                    RunCommandCenterAction(AndroidCommandKind.QueryPermissions, "Android не смог проверить доступ к установке APK.");
                    break;
                case AgnosiaActions.RequestPackageInstallAccess:
                    ActionRequestPackageInstallAccess();
                    break;
                case AgnosiaActions.ConfigureWorkKeyboard:
                    RunAction(ConfigureWorkKeyboardAsync, "Не удалось настроить клавиатуру рабочего профиля.");
                    break;
                case AgnosiaActions.QueryAllFilesAccess:
                    RunCommandCenterAction(AndroidCommandKind.QueryPermissions, "Android не смог проверить доступ ко всем файлам.");
                    break;
                case AgnosiaActions.QueryPackageState:
                    RunCommandCenterAction(AndroidCommandKind.QueryPackageState, "Android не смог проверить состояние приложения.");
                    break;
                case AgnosiaActions.QueryAppPermissions:
                    RunCommandCenterAction(AndroidCommandKind.QueryAppPermissions, "Android не смог получить разрешения приложения.");
                    break;
                case AgnosiaActions.QueryAppRisk:
                    RunCommandCenterAction(AndroidCommandKind.QueryAppRisk, "Android не смог проверить приложение.");
                    break;
                case AgnosiaActions.RequestAllFilesAccess:
                    ActionRequestAllFilesAccess();
                    break;
                case AgnosiaActions.InstallPackage:
                    RunAction(ActionInstallPackageAsync, "Android не смог подготовить установку приложения.");
                    break;
                case AgnosiaActions.UninstallPackage:
                    ActionUninstallPackage();
                    break;
                case AgnosiaActions.FreezePackage:
                    RunAction(token => ActionFreezePackageAsync(true, token), "Android не смог скрыть приложение.");
                    break;
                case AgnosiaActions.FreezeIsolatedApps:
                    RunCommandCenterAction(AndroidCommandKind.FreezeIsolatedApps, "Android не смог завершить изолированные приложения.");
                    break;
                case AgnosiaActions.UnfreezePackage:
                    RunAction(token => ActionFreezePackageAsync(false, token), "Android не смог восстановить приложение.");
                    break;
                case AgnosiaActions.RevokeRuntimePermissions:
                    RunAction(ActionRevokeRuntimePermissionsAsync,
                        "Android не смог отозвать runtime-разрешения.");
                    break;
                case AgnosiaActions.SetLockdownEnabled:
                    ActionSetLockdownEnabled();
                    break;
                case AgnosiaActions.SetLockdownInternetAccess:
                    ActionSetLockdownInternetAccess();
                    break;
                case AgnosiaActions.UnfreezeAndLaunch:
                    ActionUnfreezeAndLaunch();
                    break;
                case AgnosiaActions.SetCrossProfileInteraction:
                    ActionSetCrossProfileInteraction();
                    break;
                case AgnosiaActions.StartFileShuttleParentToWork:
                case AgnosiaActions.StartFileShuttleWorkToParent:
                    ActionStartFileShuttle();
                    break;
                case AgnosiaActions.SynchronizePreference:
                    ActionSynchronizePreference();
                    break;
                case AgnosiaActions.FinalizeProvision:
                    ActionFinalizeProvision();
                    break;
                default:
                    Finish();
                    break;
            }
        }
        catch (Exception exception)
        {
            Log.Error(LogTag, $"Failed to handle action {action}: {exception}");
            FinishWithError("Android не смог выполнить системное действие Agnosia.");
        }
    }

    private void RunAction(
        Func<CancellationToken, Task> action,
        string fallbackErrorMessage)
    {
        var cancellationToken = _destroyCancellation.Token;
        _ = RunActionAsync(action, fallbackErrorMessage, cancellationToken);
    }

    private async Task RunActionAsync(
        Func<CancellationToken, Task> action,
        string fallbackErrorMessage,
        CancellationToken cancellationToken)
    {
        try
        {
            await action(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Log.Error(LogTag, $"{fallbackErrorMessage} Details: {exception}");
            FinishWithError(fallbackErrorMessage);
        }
    }

    private void RunCommandCenterAction(AndroidCommandKind kind, string fallbackErrorMessage)
    {
        var payloadJson = CreateCommandRequestPayloadJson(kind, Intent);
        var targetProfile = _isProfileOwner
            ? AndroidCommandTargetProfile.Work
            : AndroidCommandTargetProfile.Personal;
        var envelope = new AndroidCommandEnvelope(
            _commandCorrelationId,
            kind,
            targetProfile,
            AndroidCommandInteractivity.NonInteractive,
            kind switch
            {
                AndroidCommandKind.FreezeIsolatedApps => AndroidCommandPriority.Mutation,
                AndroidCommandKind.QueryAppRisk => AndroidCommandPriority.Background,
                _ => AndroidCommandPriority.Refresh
            },
            TimeSpan.FromSeconds(30),
            payloadJson);

        RunAction(
            async cancellationToken =>
            {
                var contextFactory = ServiceRegistry.GetRequiredService<AndroidCommandExecutionContextFactory>();
                var executor = ServiceRegistry.GetRequiredService<AndroidCommandHandlerExecutor>();
                var context = contextFactory.Create(
                    this,
                    this,
                    envelope,
                    AndroidCommandTransportKind.Activity,
                    "dummy-activity");
                var result = await executor.ExecuteAsync(envelope, context, cancellationToken)
                    .ConfigureAwait(false);

                if (!result.Succeeded)
                {
                    FinishWithError(string.IsNullOrWhiteSpace(result.Message)
                        ? fallbackErrorMessage
                        : result.Message,
                        result.ErrorCode);
                    return;
                }

                var resultIntent = CreateCommandResultIntent(
                    kind,
                    result.PayloadJson,
                    result.Diagnostics,
                    Intent);
                FinishWithResult(Result.Ok, resultIntent);
            },
            fallbackErrorMessage);
    }
}
