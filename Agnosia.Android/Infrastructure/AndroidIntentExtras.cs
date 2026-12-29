using Android.Content;
using Android.OS;
using Java.Lang;

namespace Agnosia.Android.Infrastructure;

internal static class AndroidIntentExtras
{
    public static string? ReadParentCallbackLaunchId(Intent? intent)
    {
        var launchId = intent?.GetStringExtra(AndroidCommandContract.ExtraCallbackLaunchId);
        return string.IsNullOrWhiteSpace(launchId) ? null : launchId;
    }

    public static PendingIntent? ReadParentFrozenCallback(Intent? intent)
        => ReadPendingIntent(intent, AndroidCommandContract.ExtraParentFrozenCallback);

    public static PendingIntent? ReadPendingIntent(Intent? intent, string key)
    {
        if (intent is null) return null;

        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            return intent.GetParcelableExtra(
                key,
                Class.FromType(typeof(PendingIntent))) as PendingIntent;

#pragma warning disable CA1422
        return intent.GetParcelableExtra(key) as PendingIntent;
#pragma warning restore CA1422
    }

    public static PendingIntent? ReadPendingIntent(Bundle? bundle, string key)
    {
        if (bundle is null) return null;
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            return bundle.GetParcelable(key, Class.FromType(typeof(PendingIntent))) as PendingIntent;
#pragma warning disable CA1422
        return bundle.GetParcelable(key) as PendingIntent;
#pragma warning restore CA1422
    }

    public static Messenger? ReadFileShuttleCallbackMessenger(Intent? intent)
    {
        if (intent is null) return null;

        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            return intent.GetParcelableExtra(
                AndroidCommandContract.ExtraFileShuttleCallbackMessenger,
                Class.FromType(typeof(Messenger))) as Messenger;

#pragma warning disable CA1422
        return intent.GetParcelableExtra(AndroidCommandContract.ExtraFileShuttleCallbackMessenger) as Messenger;
#pragma warning restore CA1422
    }

    public static Messenger? ReadMessenger(Bundle? bundle, string key)
    {
        if (bundle is null) return null;

        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            return bundle.GetParcelable(key, Class.FromType(typeof(Messenger))) as Messenger;

#pragma warning disable CA1422
        return bundle.GetParcelable(key) as Messenger;
#pragma warning restore CA1422
    }
}
