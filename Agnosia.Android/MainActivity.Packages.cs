using Android.Content.PM;
using Android.OS;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android;

public partial class MainActivity
{
    private int _packageChangeVersion;
    private PackageChangesCallback? _packageObserver;
    private LauncherApps? _launcherApps;

    private void RegisterPackageChanges()
    {
        try
        {
            if (GetSystemService(LauncherAppsService) is not LauncherApps launcher) return;
            _launcherApps = launcher;
            _packageObserver = new PackageChangesCallback(() =>
            {
                // Both the callback and the delayed refresh run on the main looper.
                var version = ++_packageChangeVersion;
                Window?.DecorView?.PostDelayed(() =>
                {
                    if (version == _packageChangeVersion && ReferenceEquals(Current, this) &&
                        _isResumed && !IsFinishing && !IsDestroyed)
                        ServiceRegistry.NotifyPackageInventoryChanged();
                }, 800);
            });
            launcher.RegisterCallback(_packageObserver);
        }
        catch (Exception e) when (AndroidRecoverableException.IsMatch(e))
        {
            Log.Warn(LogTag, $"Package observer unavailable: {e.GetType().Name}.");
        }
    }

    private void UnregisterPackageChanges()
    {
        ++_packageChangeVersion;
        if (_packageObserver is null) return;
        try { _launcherApps?.UnregisterCallback(_packageObserver); }
        catch (Exception e) when (AndroidRecoverableException.IsMatch(e)) { }
        _packageObserver.Dispose();
        _packageObserver = null;
        _launcherApps = null;
    }

    private sealed class PackageChangesCallback(Action changed) : LauncherApps.Callback
    {
        public override void OnPackageAdded(string? packageName, UserHandle? user) => changed();
        public override void OnPackageChanged(string? packageName, UserHandle? user) => changed();
        public override void OnPackageRemoved(string? packageName, UserHandle? user) => changed();
        public override void OnPackagesAvailable(string[]? packageNames, UserHandle? user, bool replacing) => changed();
        public override void OnPackagesUnavailable(string[]? packageNames, UserHandle? user, bool replacing) => changed();
    }
}
