using Android.Content;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;
using UserHandle = Android.OS.UserHandle;

namespace Agnosia.Android.Widgets;

// LauncherApps can report hide/unhide as package removal/addition. Those operations
// have their own targeted confirmations, so coalesce real package changes separately.
internal sealed class WidgetPackageObserver(Context context, long serial)
{
    private static readonly Lock Sync = new();
    private static WidgetPackageObserver? _current;
    private readonly long _serial = serial;
    private readonly Dictionary<string, long> _policyUpdates = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private bool _refreshScheduled;

    // Called under the widget update gate, including after removal of the last instance.
    internal static void Track(Context context, long profileSerial)
    {
        if (profileSerial >= 0) LauncherPackageChanges.EnsureRegistered(context);
        lock (Sync)
        {
            if ((_current?._serial ?? -1) == profileSerial) return;
            if (_current is not null) LauncherPackageChanges.Changed -= _current.Changed;
            _current = profileSerial < 0 ? null : new WidgetPackageObserver(context.ApplicationContext ?? context, profileSerial);
            if (_current is not null) LauncherPackageChanges.Changed += _current.Changed;
        }
    }

    internal static void PolicyChanged(string package)
    {
        lock (Sync)
        {
            if (_current is not { } active) return;
            active._pending.Remove(package);
            active._policyUpdates[package] = Environment.TickCount64;
        }
    }

    private void Changed(string?[]? packages, UserHandle? user)
    {
        if (user is null || packages is not { Length: > 0 }) return;
        try
        {
            if (AndroidSystemApi.GetUserManager(context)?.GetSerialNumberForUser(user) != _serial) return;
            var ownPackage = context.PackageName;
            lock (Sync)
            {
                if (!ReferenceEquals(_current, this)) return;
                var now = Environment.TickCount64;
                foreach (var name in _policyUpdates.Where(p => now - p.Value > 2000).Select(p => p.Key).ToArray())
                    _policyUpdates.Remove(name);
                foreach (var package in packages)
                {
                    if (string.IsNullOrEmpty(package) || package == ownPackage || _policyUpdates.ContainsKey(package)) continue;
                    _pending.Add(package);
                }
                if (_refreshScheduled || _pending.Count == 0) return;
                _refreshScheduled = true;
                _ = RefreshAfterChangeAsync();
            }
        }
        catch (Exception e) when (AndroidRecoverableException.IsMatch(e))
        {
            Log.Warn("AgnosiaWidget", $"Cannot identify changed package: {e.GetType().Name}.");
        }
    }

    private async Task RefreshAfterChangeAsync()
    {
        // Group a burst of package callbacks without postponing the first update on every event.
        await Task.Delay(200).ConfigureAwait(false);
        lock (Sync)
        {
            if (!ReferenceEquals(this, _current) || _pending.Count == 0)
            {
                _refreshScheduled = false;
                return;
            }
        }
        // A cached LauncherApps callback has no execution window of its own. Run the
        // cross-profile query under the private widget receiver's GoAsync lifetime.
        try { AppsWidgetProvider.RequestPackageRefresh(context); }
        catch (Exception error) when (AndroidRecoverableException.IsMatch(error))
        {
            Log.Warn("AgnosiaWidget", $"Cannot deliver package update: {error.GetType().Name}.");
            await RefreshPendingAsync(context).ConfigureAwait(false);
        }
    }

    internal static async Task RefreshPendingAsync(Context context)
    {
        WidgetPackageObserver? observer;
        lock (Sync)
        {
            observer = _current;
            observer?._pending.Clear();
        }
        await AppWidgetCatalog.UpdateAsync(context, WidgetRefresh.Force).ConfigureAwait(false);
        lock (Sync)
        {
            if (observer is null || !ReferenceEquals(observer, _current)) return;
            if (observer._pending.Count == 0) observer._refreshScheduled = false;
            else _ = observer.RefreshAfterChangeAsync();
        }
    }
}
