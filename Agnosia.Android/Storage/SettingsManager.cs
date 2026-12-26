using Agnosia.Models;
using Android.Content;

namespace Agnosia.Android.Storage;

public sealed class SettingsManager
{
    private readonly Context _context;
    private readonly PendingBooleanSettingsSync _pending;
    internal static readonly string[] SynchronizedNames = AndroidSettingsWrite.WorkProfileDefaults.Keys.ToArray();

    public SettingsManager(Context context)
    {
        _context = context;
        var storage = ServiceRegistry.GetRequiredService<LocalStorageManager>();
        _pending = new PendingBooleanSettingsSync(
            SynchronizedNames,
            storage.GetString,
            storage.SetStringDurably,
            storage.RemoveDurably);
    }

    internal void PersistSnapshot(Action persist) => _pending.PersistSnapshot(persist);

    internal void QueueSettingsForNewProfile(LocalStorageManager storage)
    {
        // A previous work profile may already have acknowledged every setting.
        PersistSnapshot(() =>
        {
            var (booleans, pending) = AndroidSettingsWrite.ForNewWorkProfile(storage.GetBoolean);
            if (booleans.Count > 0 || pending.Count > 0) storage.SetValues(booleans, pending);
        });
    }

    public Task<OperationResult> RetryPendingAsync(CancellationToken cancellationToken = default) =>
        _pending.FlushAsync((name, value, token) =>
        {
            if (!WorkProfileLaunchPreflight.ReadAvailability(_context).CanSynchronizeSettings)
                return Task.FromResult(OperationResult.Failure("Рабочий профиль недоступен."));
            return AndroidProfileCommandGateway.SynchronizeBooleanToWorkProfileAsync(_context, name, value, token);
        }, cancellationToken);
}
