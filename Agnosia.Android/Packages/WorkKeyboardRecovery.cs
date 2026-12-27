using System.Text.Json;
using Agnosia.Android.Serialization;
using Agnosia.Android.Services;
using Android.Content;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Packages;

// Android may replace a non-Direct-Boot keyboard with a system one before the
// work profile unlocks. Only use the selection observed at actual shutdown.
internal sealed class WorkKeyboardRecovery : BroadcastReceiver
{
    private const string LogTag = "AgnosiaKeyboard";
    private static readonly Lock Sync = new();
    private static WorkKeyboardRecovery? _receiver;

    internal static void WatchShutdown(Context context)
    {
        if (context.ApplicationContext is not { } app) return;
        lock (Sync)
        {
            if (_receiver is not null) return;
            try
            {
                var receiver = new WorkKeyboardRecovery();
                using var filter = new IntentFilter(Intent.ActionShutdown);
                if (OperatingSystem.IsAndroidVersionAtLeast(33))
                    app.RegisterReceiver(receiver, filter, ReceiverFlags.NotExported);
                else
                    app.RegisterReceiver(receiver, filter);
                _receiver = receiver;
            }
            catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
            {
                Log.Warn(LogTag, $"Cannot watch work profile shutdown: {exception.GetType().Name}.");
            }
        }
    }

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent?.Action != Intent.ActionShutdown) return;
        try
        {
            if (!AgnosiaUtilities.IsProfileOwner(context)) return;
            var storage = ServiceRegistry.GetRequiredService<LocalStorageManager>();
            var boot = HiddenAppSessionMonitorService.ReadBootCount(context);
            if (KeyboardAtShutdown.Capture(AndroidKeyboardApi.Read(context), boot) is { } snapshot)
                storage.SetStringDurably(StorageKeys.WorkKeyboardAtShutdown,
                    JsonSerializer.Serialize(snapshot, AndroidStorageJsonContext.Default.KeyboardAtShutdown));
            else
                storage.RemoveDurably(StorageKeys.WorkKeyboardAtShutdown);
        }
        catch (Exception exception)
        {
            Log.Warn(LogTag, $"Cannot save work keyboard at shutdown: {exception.GetType().Name}.");
        }
    }

    internal static async Task RestoreAfterBootAsync(Context context)
    {
        try
        {
            var storage = ServiceRegistry.GetRequiredService<LocalStorageManager>();
            if (storage.GetString(StorageKeys.WorkKeyboardAtShutdown) is not { } json) return;
            storage.RemoveDurably(StorageKeys.WorkKeyboardAtShutdown);
            var previous = JsonSerializer.Deserialize(json, AndroidStorageJsonContext.Default.KeyboardAtShutdown);
            var boot = HiddenAppSessionMonitorService.ReadBootCount(context);
            if (previous is null || boot <= 0 || previous.BootCount != boot - 1) return;
            using var component = ComponentName.UnflattenFromString(previous.Id);
            if (component?.PackageName is not { } package) return;
            var inventory = await AndroidKeyboardApi.ReadAfterChangeAsync(context,
                state => state.Keyboards.Any(keyboard => keyboard.PackageName == package && keyboard.Id == previous.Id),
                CancellationToken.None).ConfigureAwait(false);
            if (inventory is null
                || previous.GetRestoreTarget(inventory, boot) is not { } target
                || HiddenAppSessionMonitorService.GetPackagesAwaitingHide().Contains(target.PackageName)) return;
            var restored = AndroidKeyboardApi.TrySelect(context, target, inventory.SelectedId);
            Log.Info(LogTag, $"Work keyboard restored after unlock: {restored}.");
        }
        catch (Exception exception)
        {
            Log.Warn(LogTag, $"Cannot restore work keyboard after unlock: {exception.GetType().Name}.");
        }
    }
}
