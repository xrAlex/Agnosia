using Android.Content;

namespace Agnosia.Android.Receivers;

// These protected system broadcasts are delivered to registered receivers, not manifest receivers.
public sealed class CommandProfileAvailabilityReceiver : BroadcastReceiver
{
    private Action? _availabilityChanged;

    public static CommandProfileAvailabilityReceiver Register(Context context, Action? availabilityChanged = null)
    {
        var receiver = new CommandProfileAvailabilityReceiver { _availabilityChanged = availabilityChanged };
        using var filter = new IntentFilter();
        foreach (var action in new[] { Intent.ActionManagedProfileAvailable, Intent.ActionManagedProfileUnavailable,
                     Intent.ActionManagedProfileUnlocked, Intent.ActionManagedProfileRemoved, Intent.ActionManagedProfileAdded })
            filter.AddAction(action);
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
        if (ProviderTransportOptions.Enabled)
            ServiceRegistry.GetRequiredService<CommandAccessCoordinator>().NotifyProfileAvailabilityChanged();
        else
            AndroidQueryCache.Shared.ClearOwnerCheck();
        AndroidQueryCache.Shared.ClearBoolean();
        AndroidQueryCache.Shared.ClearAppInventoryQueries();
        _availabilityChanged?.Invoke();
    }
}
