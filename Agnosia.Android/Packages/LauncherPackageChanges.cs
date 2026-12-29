using Android.Content;
using Android.Content.PM;
using Android.OS;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Packages;

// Android can still deliver queued package events after UnregisterCallback.
// Keep the Java peer alive for the process and detach only managed subscribers.
internal sealed class LauncherPackageChanges : LauncherApps.Callback
{
    private sealed record Registration(LauncherApps Launcher, LauncherPackageChanges Observer);

    private static readonly Lock Sync = new();
    private static Registration? _registration;

    internal static event Action<string?[]?, UserHandle?>? Changed;

    internal static void EnsureRegistered(Context context)
    {
        lock (Sync)
        {
            if (_registration is not null) return;
            try
            {
                var app = context.ApplicationContext ?? context;
                if (app.GetSystemService(Context.LauncherAppsService) is not LauncherApps launcher) return;
                var observer = new LauncherPackageChanges();
                using var handler = new global::Android.OS.Handler(Looper.MainLooper!);
                launcher.RegisterCallback(observer, handler);
                _registration = new Registration(launcher, observer);
            }
            catch (Exception error) when (AndroidRecoverableException.IsMatch(error))
            {
                Log.Warn("AgnosiaPackages", $"Package observer unavailable: {error.GetType().Name}.");
            }
        }
    }

    public override void OnPackageAdded(string? packageName, UserHandle? user) => Changed?.Invoke([packageName], user);
    public override void OnPackageChanged(string? packageName, UserHandle? user) => Changed?.Invoke([packageName], user);
    public override void OnPackageRemoved(string? packageName, UserHandle? user) => Changed?.Invoke([packageName], user);
    public override void OnPackagesAvailable(string[]? packageNames, UserHandle? user, bool replacing) =>
        Changed?.Invoke(packageNames, user);
    public override void OnPackagesUnavailable(string[]? packageNames, UserHandle? user, bool replacing) =>
        Changed?.Invoke(packageNames, user);
}
