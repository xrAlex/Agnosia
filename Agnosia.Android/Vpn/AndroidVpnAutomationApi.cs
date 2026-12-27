using Agnosia.Models;
using Agnosia.Android.Api.Permissions;
using Agnosia.Android.Api.Vpn;
using Agnosia.Android.Storage;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Vpn;

public static class AndroidVpnAutomationApi
{
    private const string LogTag = "AgnosiaVpnAutomation";
    private const string CallerHint = "Agnosia";

    private static readonly VpnClientDefinition[] VpnClients =
    [
        new(
            VpnAutomationClientKind.ClashMeta,
            "Clash Meta for Android",
            "com.github.metacubex.clash.meta",
            "com.github.metacubex.clash.meta.action.START_CLASH",
            ActivityClassName: "com.github.kr328.clash.ExternalControlActivity",
            RequireExplicitActivity: true),
        new(
            VpnAutomationClientKind.Happ,
            "Happ",
            "com.happproxy",
            string.Empty,
            ToggleAction: "com.happproxy.action.widget.click",
            ReceiverClassName: "com.happproxy.receiver.WidgetProvider"),
        new(
            VpnAutomationClientKind.Tunguska,
            "Tunguska",
            "io.acionyx.tunguska",
            "io.acionyx.tunguska.action.AUTOMATION_START",
            ActivityClassName: "io.acionyx.tunguska.app.AutomationRelayActivity",
            RequireExplicitActivity: true),
        new(
            VpnAutomationClientKind.FlClash,
            "FlClash",
            "com.follow.clash",
            "com.follow.clash.action.START",
            ActivityClassName: "com.follow.clash.TempActivity",
            RequireExplicitActivity: true,
            IsolateActivityTask: true),
        new(
            VpnAutomationClientKind.FlClashX,
            "FlClashX",
            "com.follow.clashx",
            "com.follow.clashx.action.START",
            ActivityClassName: "com.follow.clashx.TempActivity",
            RequireExplicitActivity: true,
            IsolateActivityTask: true),
        new(
            VpnAutomationClientKind.Incy,
            "INCY",
            "llc.itdev.incy",
            "llc.itdev.incy.CONNECT",
            "llc.itdev.incy.DISCONNECT",
            ReceiverClassName: "llc.itdev.incy.receiver.VpnIntentReceiver"),
        new(
            VpnAutomationClientKind.LxBox,
            "L×Box",
            "com.leadaxe.lxbox",
            "com.leadaxe.lxbox.START_VPN",
            ReceiverClassName: "com.leadaxe.lxbox.vpn.LxBoxIntentReceiver"),
        new(
            VpnAutomationClientKind.Karing,
            "Karing",
            "com.nebula.karing",
            "com.nebula.karing.action.CONNECT",
            ReceiverClassName: "com.nebula.karing.AutomationCommandReceiver"),
        new(
            VpnAutomationClientKind.WgTunnel,
            "WG Tunnel",
            WgTunnelAutomation.Package,
            WgTunnelAutomation.StartAction,
            ReceiverClassName: WgTunnelAutomation.Receiver),
        new(
            VpnAutomationClientKind.Exclave,
            "Exclave",
            "com.github.dyhkwong.sagernet",
            string.Empty,
            ActivityClassName: "io.nekohasekai.sagernet.QuickToggleShortcut",
            RequireExplicitActivity: true),
        new(
            VpnAutomationClientKind.Husi,
            "husi",
            "fr.husi",
            string.Empty,
            ActivityClassName: "fr.husi.QuickToggleShortcut",
            RequireExplicitActivity: true),
        new(
            VpnAutomationClientKind.NekoBoxPlus,
            "NekoBox",
            ["com.nb4a.plus", "moe.nb4a"],
            string.Empty,
            activityClassName: "io.nekohasekai.sagernet.QuickToggleShortcut",
            requireExplicitActivity: true),
        ..VpnEnableShortcut.Clients.Select(client => new VpnClientDefinition(
            client.Kind, client.DisplayName, client.PackageName, Intent.ActionMain,
            ActivityClassName: client.ActivityClassName, RequireExplicitActivity: true)),
        ..VpnTaskerClientCatalog.Clients.Select(client => new VpnClientDefinition(
            client.Kind,
            client.DisplayName,
            client.PackageNames[0],
            VpnTaskerClientCatalog.FireSettingAction,
            ReceiverClassName: client.ReceiverClassName,
            UsesTaskerStart: true)
        {
            PackageNames = client.PackageNames
        })
    ];

    internal static IEnumerable<string> ClientPackageNames => VpnClients.SelectMany(client => client.PackageNames);

    public static Task<OperationResult> EnableConfiguredVpnAfterWorkFreezeAsync(Context context, string trigger)
    {
        return RestoreConfiguredVpnAsync(context, trigger, requireEnableAfterFreeze: true);
    }

    public static Task<OperationResult> RestoreConfiguredVpnAfterFailedWorkLaunchAsync(
        Context context,
        string trigger)
    {
        return RestoreConfiguredVpnAsync(context, trigger, requireEnableAfterFreeze: false);
    }

    public static OperationResult CheckRestoreBeforeTakeover(Context context)
    {
        var storage = ServiceRegistry.GetRequiredService<LocalStorageManager>();
        if (!storage.GetBoolean(StorageKeys.DisableVpnBeforeWorkLaunch) || !storage.VpnAutoRestoreEnabled
            || !PersonalVpnPresence.IsActive(context))
            return OperationResult.Success(string.Empty);
        if (!AndroidPermissionApi.HasOverlayPermission(context))
            return OperationResult.Failure("Для восстановления VPN разрешите показ поверх окон в настройках VPN Guard.");
        var definition = ResolveInstalledPackage(context, ResolveClient(AndroidSettingsStore.LoadVpnAfterWorkFreezeClient(storage)));
        if (!CanStartClient(context, definition))
        {
            if (!IsPackageInstalled(context.PackageManager, definition.PackageName))
                return OperationResult.Failure($"VPN-клиент {definition.DisplayName} ({definition.PackageName}) не установлен. Проверьте выбранный клиент в настройках VPN Guard.");
            if (definition.Kind == VpnAutomationClientKind.LxBox)
                return OperationResult.Failure("L×Box не принимает команду восстановления VPN. Включите приём команд в настройках L×Box → Автоматизация и проверьте версию приложения.");
            return OperationResult.Failure($"Установленный VPN-клиент {definition.DisplayName} ({definition.PackageName}) не предоставляет Agnosia доступную команду восстановления. Эта сборка клиента не поддерживает автоматизацию VPN Guard.");
        }
        if (definition.Kind == VpnAutomationClientKind.Tunguska
            && string.IsNullOrWhiteSpace(storage.GetString(StorageKeys.TunguskaAutomationToken)))
            return OperationResult.Failure("Для восстановления Tunguska требуется токен автоматизации.");
        if (definition.Kind == VpnAutomationClientKind.WgTunnel
            && string.IsNullOrWhiteSpace(storage.GetString(StorageKeys.WgTunnelKey)))
            return OperationResult.Failure(WgTunnelAutomation.MissingKey);
        return OperationResult.Success(string.Empty);
    }

    private static bool CanStartClient(Context context, VpnClientDefinition definition)
    {
        try
        {
            if (context.PackageManager is not { } manager || !IsPackageInstalled(manager, definition.PackageName)) return false;
            if (definition.ReceiverClassName is { } receiver)
            {
                var intent = new Intent(definition.ToggleAction ?? definition.StartAction);
                intent.SetComponent(new ComponentName(definition.PackageName, receiver));
                return manager.QueryBroadcastReceivers(intent, 0)?.Any(result =>
                    result.ActivityInfo is { Enabled: true, Exported: true } info
                    && info.ApplicationInfo?.Enabled == true
                    && (string.IsNullOrWhiteSpace(info.Permission)
                        || context.CheckSelfPermission(info.Permission) == Permission.Granted)) == true;
            }
            var activity = manager.ResolveActivity(CreateStartActivityIntent(definition, definition.RequireExplicitActivity), 0)?.ActivityInfo;
            return activity is { Enabled: true, Exported: true } && activity.ApplicationInfo?.Enabled == true
                && (string.IsNullOrWhiteSpace(activity.Permission) || context.CheckSelfPermission(activity.Permission) == Permission.Granted);
        }
        catch (Exception exception)
        {
            Log.Warn(LogTag, $"VPN restore preflight failed: {exception.Message}");
            return false;
        }
    }

    private static async Task<OperationResult> RestoreConfiguredVpnAsync(
        Context context,
        string trigger,
        bool requireEnableAfterFreeze)
    {
        AgnosiaRuntime.Initialize(context);
        var storage = ServiceRegistry.GetRequiredService<LocalStorageManager>();
        bool CanRestore() => storage.VpnAutoRestoreEnabled &&
            (!requireEnableAfterFreeze || storage.GetBoolean(StorageKeys.DisableVpnBeforeWorkLaunch));
        if (!CanRestore())
        {
            Log.Debug(LogTag, $"Enable-after-freeze is disabled. trigger={trigger}.");
            return OperationResult.Success(string.Empty);
        }

        if (PersonalVpnPresence.IsActive(context))
        {
            Log.Debug(LogTag, $"VPN is already active; skipping enable-after-freeze command. trigger={trigger}.");
            return OperationResult.Success(string.Empty);
        }

        var definition = ResolveInstalledPackage(context, ResolveClient(AndroidSettingsStore.LoadVpnAfterWorkFreezeClient(storage)));
        Log.Debug(LogTag,
            $"Starting VPN after work freeze. client={definition.DisplayName}, trigger={trigger}.");

        try
        {
            // Serialize just the dispatch with preference writes. Waiting for the VPN must not block opt-out.
            OperationResult? sent = null;
            ServiceRegistry.GetRequiredService<SettingsManager>().PersistSnapshot(() =>
            {
                if (CanRestore()) sent = StartClient(context, definition, storage);
            });
            if (sent is null) return OperationResult.Success(string.Empty);
            if (!sent.Value.Succeeded) return sent.Value;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(10))
            {
                if (!CanRestore()) return OperationResult.Success(string.Empty);
                if (PersonalVpnPresence.IsActive(context))
                {
                    Log.Info(LogTag, $"External VPN detected after restore command. client={definition.DisplayName}, trigger={trigger}.");
                    return OperationResult.Success("VPN обнаружен после команды восстановления.");
                }
                await Task.Delay(500).ConfigureAwait(false);
            }
            if (definition.Kind == VpnAutomationClientKind.RawlineMobile)
                return OperationResult.Failure(RawlineEnableRequest.AwaitingVpn);
            return OperationResult.Failure($"Команда отправлена в {definition.DisplayName}, но VPN пока не обнаружен. Agnosia повторит проверку восстановления.");
        }
        catch (ActivityNotFoundException)
        {
            var message = $"VPN-клиент {definition.DisplayName} не найден или не принимает команду запуска.";
            Log.Warn(LogTag, $"{message} package={definition.PackageName}.");
            return OperationResult.Failure(message);
        }
        catch (Exception exception)
        {
            var message = $"Не удалось отправить команду запуска VPN для {definition.DisplayName}.";
            Log.Warn(LogTag, $"{message} error={exception.GetType().Name}");
            return OperationResult.Failure(message);
        }
    }

    private static OperationResult StartClient(
        Context context,
        VpnClientDefinition definition,
        LocalStorageManager storage)
    {
        if (definition.UsesTaskerStart)
        {
            SendTaskerStartBroadcast(context, definition);
            return CreateStartCommandSuccess(definition);
        }

        switch (definition.Kind)
        {
            case VpnAutomationClientKind.Happ:
                SendToggleBroadcast(context, definition);
                Log.Warn(
                    LogTag,
                    "Happ command is toggle-only; it can disable VPN if the client is already connected.");
                return CreateStartCommandSuccess(definition);
            case VpnAutomationClientKind.Tunguska:
                return StartTunguska(context, definition, storage);
            case VpnAutomationClientKind.WgTunnel:
                return StartWgTunnel(context, definition, storage);
            case VpnAutomationClientKind.RawlineMobile:
                VpnRestoreOwnershipCodec.TryDeserialize(storage.GetString(StorageKeys.VpnRestoreOwnershipState), out var state);
                return RawlineEnableRequest.SendOnce(state, storage.GetString(StorageKeys.RawlineRequestedLaunchId),
                    () => StartActivityClient(context, definition),
                    id =>
                    {
                        if (id is null) storage.RemoveDurably(StorageKeys.RawlineRequestedLaunchId);
                        else storage.SetStringDurably(StorageKeys.RawlineRequestedLaunchId, id);
                    });
            case VpnAutomationClientKind.Incy:
            case VpnAutomationClientKind.LxBox:
            case VpnAutomationClientKind.Karing:
                SendStartBroadcast(context, definition);
                return CreateStartCommandSuccess(definition);
            default:
                return StartActivityClient(context, definition);
        }
    }

    private static OperationResult StartActivityClient(Context context, VpnClientDefinition definition)
    {
        var intent = CreateStartActivityIntent(definition, definition.RequireExplicitActivity);
        if (definition.IsolateActivityTask) AddIsolatedActivityTaskFlags(intent);

        if (AndroidIntentApi.TryStartActivity(
                context,
                intent,
                LogTag,
                $"VPN-клиент {definition.DisplayName} не найден или не принимает команду запуска.",
                out var error))
        {
            Log.Info(LogTag,
                $"StartActivity command sent. client={definition.DisplayName}, action={definition.StartAction}.");
            return CreateStartCommandSuccess(definition);
        }

        if (definition.RequireExplicitActivity || string.IsNullOrWhiteSpace(definition.ActivityClassName))
            return OperationResult.Failure(error ??
                                           $"VPN-клиент {definition.DisplayName} не найден или не принимает команду запуска.");

        var fallbackIntent = CreateStartActivityIntent(definition, true);
        if (definition.IsolateActivityTask) AddIsolatedActivityTaskFlags(fallbackIntent);

        if (!AndroidIntentApi.TryStartActivity(
                context,
                fallbackIntent,
                LogTag,
                $"VPN-клиент {definition.DisplayName} не найден или не принимает резервную команду запуска.",
                out error))
            return OperationResult.Failure(error ?? $"VPN-клиент {definition.DisplayName} не найден или не принимает команду запуска.");
        
        Log.Info(LogTag, $"StartActivity fallback command sent. client={definition.DisplayName}, component={definition.ActivityClassName}.");
        
        return CreateStartCommandSuccess(definition);

    }

    private static Intent CreateStartActivityIntent(VpnClientDefinition definition, bool useComponent)
    {
        var intent = string.IsNullOrWhiteSpace(definition.StartAction)
            ? new Intent()
            : new Intent(definition.StartAction);
        if (!string.IsNullOrWhiteSpace(definition.StartAction)) intent.AddCategory(Intent.CategoryDefault);

        intent.SetPackage(definition.PackageName);
        intent.AddFlags(ActivityFlags.NewTask);
        if (useComponent && !string.IsNullOrWhiteSpace(definition.ActivityClassName))
            intent.SetComponent(new ComponentName(definition.PackageName, definition.ActivityClassName));

        return intent;
    }

    private static void AddIsolatedActivityTaskFlags(Intent intent)
    {
        intent.AddFlags(
            ActivityFlags.MultipleTask
            | ActivityFlags.NoHistory
            | ActivityFlags.ExcludeFromRecents
            | ActivityFlags.NoAnimation);
    }

    private static void SendToggleBroadcast(Context context, VpnClientDefinition definition)
    {
        var toggleAction = definition.ToggleAction
                           ?? throw new InvalidOperationException(
                               "VPN client definition does not provide a toggle action.");
        var receiverClassName = definition.ReceiverClassName
                                ?? throw new InvalidOperationException(
                                    "VPN client definition does not provide a receiver class.");
        var intent = new Intent(toggleAction);
        intent.SetPackage(definition.PackageName);
        intent.SetComponent(new ComponentName(definition.PackageName, receiverClassName));
        context.SendBroadcast(intent);
        Log.Info(LogTag, $"Toggle broadcast sent. client={definition.DisplayName}, action={toggleAction}.");
    }

    private static void SendStartBroadcast(Context context, VpnClientDefinition definition)
    {
        var receiverClassName = definition.ReceiverClassName
                                ?? throw new InvalidOperationException(
                                    "VPN client definition does not provide a receiver class.");
        var intent = new Intent(definition.StartAction);
        intent.SetPackage(definition.PackageName);
        intent.SetComponent(new ComponentName(definition.PackageName, receiverClassName));
        context.SendBroadcast(intent);
        Log.Info(LogTag, $"Start broadcast sent. client={definition.DisplayName}, action={definition.StartAction}.");
    }

    private static void SendTaskerStartBroadcast(Context context, VpnClientDefinition definition)
    {
        var receiverClassName = definition.ReceiverClassName
                                ?? throw new InvalidOperationException(
                                    "VPN client definition does not provide a Tasker receiver class.");
        var settings = new Bundle();
        settings.PutBoolean(VpnTaskerClientCatalog.SwitchExtra, true);
        settings.PutString(VpnTaskerClientCatalog.GuidExtra, VpnTaskerClientCatalog.DefaultGuid);

        var intent = new Intent(VpnTaskerClientCatalog.FireSettingAction);
        intent.SetPackage(definition.PackageName);
        intent.SetComponent(new ComponentName(definition.PackageName, receiverClassName));
        intent.PutExtra(VpnTaskerClientCatalog.BundleExtra, settings);
        context.SendBroadcast(intent);
        Log.Info(LogTag, $"Tasker start broadcast sent. client={definition.DisplayName}.");
    }

    private static OperationResult StartWgTunnel(Context context, VpnClientDefinition definition,
        LocalStorageManager storage)
    {
        using var intent = new Intent(WgTunnelAutomation.StartAction);
        intent.SetComponent(new ComponentName(WgTunnelAutomation.Package, WgTunnelAutomation.Receiver));
        if (!WgTunnelAutomation.TryAddStartExtras(storage.GetString(StorageKeys.WgTunnelKey),
                storage.GetString(StorageKeys.WgTunnelName), (key, value) => intent.PutExtra(key, value)))
            return OperationResult.Failure(WgTunnelAutomation.MissingKey);
        context.SendBroadcast(intent);
        Log.Info(LogTag, "WG Tunnel start broadcast sent.");
        return CreateStartCommandSuccess(definition);
    }

    private static OperationResult StartTunguska(Context context, VpnClientDefinition definition,
        LocalStorageManager storage)
    {
        var token = storage.GetString(StorageKeys.TunguskaAutomationToken)?.Trim();
        if (string.IsNullOrWhiteSpace(token))
            return OperationResult.Failure($"Не удалось отправить команду запуска VPN для {definition.DisplayName}.");

        var intent = CreateStartActivityIntent(definition, true);
        intent.PutExtra("automation_token", token);
        intent.PutExtra("caller_hint", CallerHint);
        if (!AndroidIntentApi.TryStartActivity(
                context,
                intent,
                LogTag,
                $"VPN-клиент {definition.DisplayName} не найден или не принимает команду запуска.",
                out var error))
            return OperationResult.Failure(error ??
                                           $"Не удалось отправить команду запуска VPN для {definition.DisplayName}.");

        Log.Info(LogTag, "Tunguska automation start command sent.");
        return CreateStartCommandSuccess(definition);
    }

    private static OperationResult CreateStartCommandSuccess(VpnClientDefinition definition)
    {
        return OperationResult.Success($"Команда запуска VPN отправлена в {definition.DisplayName}.");
    }

    private static VpnClientDefinition ResolveClient(VpnAutomationClientKind kind)
    {
        foreach (var definition in VpnClients)
            if (definition.Kind == kind)
                return definition;

        return VpnClients.First(definition => definition.Kind == VpnAutomationClientKind.FlClash);
    }

    private static VpnClientDefinition ResolveInstalledPackage(Context context, VpnClientDefinition definition)
    {
        if (definition.PackageNames.Length <= 1) return definition;

        var packageName = VpnClientPackageSelector.Select(
            definition.PackageNames,
            candidate => IsPackageInstalled(context.PackageManager, candidate),
            candidate => CanStartClient(context, definition with { PackageName = candidate }));
        return definition with { PackageName = packageName };
    }

    private static bool IsPackageInstalled(PackageManager? packageManager, string packageName)
    {
        if (packageManager is null || string.IsNullOrWhiteSpace(packageName)) return false;

        try
        {
            packageManager.GetPackageInfo(packageName, 0);
            return true;
        }
        catch (Exception exception) when (exception is PackageManager.NameNotFoundException
                                          || AndroidRecoverableException.IsMatch(exception))
        {
            return false;
        }
    }

    private sealed record VpnClientDefinition(
        VpnAutomationClientKind Kind,
        string DisplayName,
        string PackageName,
        string StartAction,
        string? StopAction = null,
        string? ToggleAction = null,
        string? ActivityClassName = null,
        string? ReceiverClassName = null,
        bool RequireExplicitActivity = false,
        bool IsolateActivityTask = false,
        bool UsesTaskerStart = false)
    {
        public string[] PackageNames { get; init; } = [PackageName];

        public VpnClientDefinition(
            VpnAutomationClientKind kind,
            string displayName,
            string[] packageNames,
            string startAction,
            string? stopAction = null,
            string? toggleAction = null,
            string? activityClassName = null,
            string? receiverClassName = null,
            bool requireExplicitActivity = false,
            bool isolateActivityTask = false)
            : this(
                kind,
                displayName,
                packageNames.Length > 0 ? packageNames[0] : string.Empty,
                startAction,
                stopAction,
                toggleAction,
                activityClassName,
                receiverClassName,
                requireExplicitActivity,
                isolateActivityTask)
        {
            PackageNames = packageNames;
        }
    }
}
