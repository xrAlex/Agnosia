using Android.OS;

namespace Agnosia.Android;

public partial class MainActivity
{
    private int _packageChangeVersion;

    private void RegisterPackageChanges()
    {
        LauncherPackageChanges.EnsureRegistered(this);
        LauncherPackageChanges.Changed += OnPackagesChanged;
    }

    private void UnregisterPackageChanges()
    {
        ++_packageChangeVersion;
        LauncherPackageChanges.Changed -= OnPackagesChanged;
    }

    private void OnPackagesChanged(string?[]? packages, UserHandle? user)
    {
        // Both the callback and the delayed refresh run on the main looper.
        if (!ReferenceEquals(Current, this) || IsFinishing || IsDestroyed) return;
        var version = ++_packageChangeVersion;
        Window?.DecorView?.PostDelayed(() =>
        {
            if (version == _packageChangeVersion && ReferenceEquals(Current, this) &&
                _isResumed && !IsFinishing && !IsDestroyed)
                ServiceRegistry.NotifyPackageInventoryChanged();
        }, 800);
    }
}
