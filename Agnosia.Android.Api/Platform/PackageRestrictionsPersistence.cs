using Android.Content;
using Android.Content.PM;
using Android.OS;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Api.Platform;

// This component stays disabled in both Default and Disabled states. It has no intent filters.
[BroadcastReceiver(Name = "com.agnosia.app.PackageRestrictionsPersistence", Enabled = false, Exported = false)]
public sealed class PackageRestrictionsPersistence : BroadcastReceiver
{
    private static readonly Lock Sync = new();

    public override void OnReceive(Context? context, Intent? intent) { }

    internal static void Persist()
    {
        if (Looper.MainLooper?.IsCurrentThread == true)
            _ = Task.Run(Write);
        else
            Write();
    }

    private static void Write()
    {
        try
        {
            // PackageManager defers hidden-state writes. A reboot in that interval can leave
            // DevicePolicyEngine replaying a different state before broadcasts are allowed.
            // SYNCHRONOUS persists the user's restrictions only on a real component state change.
            var context = global::Android.App.Application.Context;
            var packages = context.PackageManager ?? throw new InvalidOperationException();
            using var marker = new ComponentName(context, Java.Lang.Class.FromType(typeof(PackageRestrictionsPersistence)));
            lock (Sync)
            {
                var next = packages.GetComponentEnabledSetting(marker) == ComponentEnabledState.Disabled
                    ? ComponentEnabledState.Default
                    : ComponentEnabledState.Disabled;
                packages.SetComponentEnabledSetting(marker, next,
                    ComponentEnableOption.DontKillApp | ComponentEnableOption.Synchronous);
            }
        }
        catch (Exception exception)
        {
            // The policy already changed. Keep monitoring it and let Android finish its scheduled write.
            Log.Warn("AgnosiaPolicy", $"Could not persist profile restrictions immediately: {exception.GetType().Name}.");
        }
    }
}
