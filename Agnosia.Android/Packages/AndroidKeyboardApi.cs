using Agnosia.Android.Receivers;
using Android.Content;
using Android.Content.PM;
using Android.Provider;
using Android.Views.InputMethods;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Packages;

internal static class AndroidKeyboardApi
{
    private const string LogTag = "AgnosiaKeyboard";

    internal static bool DeclaresInputMethod(Context context, string packageName)
    {
        try
        {
            var package = context.PackageManager?.GetPackageInfo(packageName, PackageInfoFlags.Services);
            return package?.Services?.Any(service => service.Exported
                && service.Permission == global::Android.Manifest.Permission.BindInputMethod) == true;
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception)
                                          || exception is PackageManager.NameNotFoundException)
        {
            Log.Warn(LogTag, $"Cannot check keyboard service: {exception.GetType().Name}.");
            return false;
        }
    }

    internal static async Task<string?> FindRestoredKeyboardAsync(
        Context context, string packageName, CancellationToken token)
    {
        // The personal copy may have been removed by a move. Only wait for
        // registration when the restored work package declares an IME service.
        if (!DeclaresInputMethod(context, packageName)) return null;
        var inventory = await ReadAfterChangeAsync(context, state => state.ForPackage(packageName) is not null, token)
            .ConfigureAwait(false);
        return inventory?.ForPackage(packageName)?.Id;
    }

    internal static Task<KeyboardInventory?> ReadAfterChangeAsync(
        Context context, Func<KeyboardInventory, bool>? ready, CancellationToken token) =>
        Task.Run(async () =>
        {
            // Profile setup, installation and visibility changes can finish before IME registration.
            for (var attempt = 0; ; attempt++)
            {
                var inventory = Read(context);
                if (ready is null || attempt >= 10 || (inventory is not null && ready(inventory)))
                    return inventory;
                await Task.Delay(200, token).ConfigureAwait(false);
            }
        }, token);

    internal static KeyboardInventory? Read(Context context)
    {
        try
        {
            if (context.GetSystemService(Context.InputMethodService) is not InputMethodManager manager
                || manager.InputMethodList is not { } methods
                || manager.EnabledInputMethodList is not { } enabledMethods)
                return null;

            // Only methods registered by Android qualify. A manifest intent filter alone
            // does not make an app a keyboard, and an IME may provide voice input only.
            var selected = Settings.Secure.GetString(context.ContentResolver, Settings.Secure.DefaultInputMethod);
            var enabled = enabledMethods.Select(method => method.Id).ToHashSet(StringComparer.Ordinal);
            var registered = new HashSet<string>(StringComparer.Ordinal);
            var keyboards = new List<TextKeyboard>();
            foreach (var method in methods)
            {
                if (method.Id is not { Length: > 0 } id) continue;
                registered.Add(id);
                if (method.PackageName is not { Length: > 0 } package
                    || method.ServiceInfo is not { ApplicationInfo: { } app } service
                    || !KeyboardInventory.IsTextKeyboard(service.Exported,
                        service.Permission == global::Android.Manifest.Permission.BindInputMethod, method.SubtypeCount,
                        index => method.GetSubtypeAt(index) is { } subtype
                                 && KeyboardInventory.IsTextSubtype(subtype.Mode, subtype.IsAuxiliary)))
                    continue;
                keyboards.Add(new TextKeyboard(id, package, AndroidWorkProfilePackageClassifier.IsSystemApp(app),
                    enabled.Contains(id), service.DirectBootAware));
            }

            return new KeyboardInventory(selected, keyboards, registered);
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            Log.Warn(LogTag, $"Cannot read input methods: {exception.GetType().Name}.");
            return null;
        }
    }

    internal static bool TrySelect(Context context, TextKeyboard keyboard, string? previousId)
    {
        try
        {
            if (!keyboard.Enabled || !AgnosiaUtilities.IsProfileOwner(context)) return false;
            var policy = AndroidSystemApi.GetDevicePolicyManager(context);
            if (policy is null) return false;
            var selected = Settings.Secure.GetString(context.ContentResolver, Settings.Secure.DefaultInputMethod);
            if (selected == keyboard.Id) return true;
            if (selected != previousId) return false;
            // The profile owner may choose an enabled method. Only Android Settings
            // can grant the user's consent to enable a new keyboard.
            policy.SetSecureSetting(AgnosiaUtilities.GetAdminComponent(context, typeof(AgnosiaDeviceAdminReceiver)),
                Settings.Secure.DefaultInputMethod!, keyboard.Id);
            return Settings.Secure.GetString(context.ContentResolver, Settings.Secure.DefaultInputMethod) == keyboard.Id;
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            Log.Warn(LogTag, $"Cannot select work keyboard: {exception.GetType().Name}.");
            return false;
        }
    }
}
