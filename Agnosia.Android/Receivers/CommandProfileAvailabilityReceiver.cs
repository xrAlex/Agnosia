using Android.Content;

namespace Agnosia.Android.Receivers;

// These protected system broadcasts are delivered to registered receivers, not manifest receivers.
public sealed class CommandProfileAvailabilityReceiver : BroadcastReceiver
{
    private static readonly Lock Sync = new();
    private static CommandProfileAvailabilityReceiver? _registered;
    private Action? _availabilityChanged;
    internal static event Action? AvailabilityChanged;

    // The personal process can be started by a widget without any active MainActivity.
    internal static void EnsureRegistered(Context context)
    {
        lock (Sync)
            _registered ??= Register(context.ApplicationContext ?? context, static () => AvailabilityChanged?.Invoke());
    }

    public static CommandProfileAvailabilityReceiver Register(Context context, Action? availabilityChanged = null)
    {
        var receiver = new CommandProfileAvailabilityReceiver { _availabilityChanged = availabilityChanged };
        using var filter = new IntentFilter();
        foreach (var action in new[] { Intent.ActionManagedProfileAvailable, Intent.ActionManagedProfileUnavailable,
                     Intent.ActionManagedProfileUnlocked, Intent.ActionManagedProfileRemoved, Intent.ActionManagedProfileAdded })
            filter.AddAction(action);
        // Quiet mode can defer MANAGED_PROFILE_UNAVAILABLE until the cached
        // process is active again. The user controller also reports the actual stop.
        filter.AddAction(Intent.ActionProfileInaccessible);
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            context.RegisterReceiver(receiver, filter, ReceiverFlags.NotExported);
        else
            context.RegisterReceiver(receiver, filter);
        return receiver;
    }

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null) return;
        AgnosiaRuntime.Initialize(context);
        if (intent?.Action == Intent.ActionProfileInaccessible && !IsOurProfile(context, intent)) return;
        if (ProviderTransportOptions.Enabled)
            ServiceRegistry.GetRequiredService<CommandAccessCoordinator>().NotifyProfileAvailabilityChanged();
        else
            AndroidQueryCache.Shared.ClearOwnerCheck();
        AndroidQueryCache.Shared.ClearBoolean();
        AndroidQueryCache.Shared.ClearAppInventoryQueries();
        var delivery = GoAsync();
        var app = context.ApplicationContext ?? context;
        var mode = intent?.Action switch
        {
            Intent.ActionManagedProfileRemoved => Widgets.WidgetRefresh.ProfileRemoved,
            Intent.ActionProfileInaccessible or Intent.ActionManagedProfileUnavailable => Widgets.WidgetRefresh.ProfileUnavailable,
            Intent.ActionManagedProfileAvailable or Intent.ActionManagedProfileUnlocked => Widgets.WidgetRefresh.IfStale,
            _ => Widgets.WidgetRefresh.Force
        };
        _ = Task.Run(async () =>
        {
            try { await Widgets.AppWidgetCatalog.UpdateAsync(app, mode).ConfigureAwait(false); }
            finally { delivery?.Finish(); }
        });
        _availabilityChanged?.Invoke();
    }

    private static bool IsOurProfile(Context context, Intent intent)
    {
        // PROFILE_INACCESSIBLE can also refer to Private Space or another profile.
        var serial = Widgets.WidgetProfile.StoredSerial;
        try
        {
            return serial >= 0 && AndroidProvisioningApi.GetManagedProfileUserHandle(intent) is { } user
                && AndroidSystemApi.GetUserManager(context)?.GetSerialNumberForUser(user) == serial;
        }
        catch (Exception e) when (AndroidRecoverableException.IsMatch(e)) { return false; }
    }
}
