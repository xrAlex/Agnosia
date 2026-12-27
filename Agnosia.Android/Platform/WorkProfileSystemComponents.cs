using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.OS;
using Android.Webkit;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;
using Policy = Agnosia.Android.Platform.WorkProfileSystemComponentPolicy;

namespace Agnosia.Android.Platform;

internal static class WorkProfileSystemComponents
{
    private const string Tag = nameof(WorkProfileSystemComponents);
    private const PackageInfoFlags Firmware = PackageInfoFlags.MatchSystemOnly | PackageInfoFlags.MatchUninstalledPackages;
    private const PackageInfoFlags IncludingDisabled = Firmware | PackageInfoFlags.MatchDisabledComponents;

    public static void TryEnsure(Context context, Type adminReceiverType)
    {
        try
        {
            if (context.PackageManager is not { } packages
                || AndroidSystemApi.GetUserManager(context) is not { } users
                || AndroidSystemApi.GetDevicePolicyManager(context) is not { } manager)
                return;
            var managed = users.IsManagedProfile;
            var owner = manager.IsProfileOwnerApp(context.PackageName);
            using var admin = AgnosiaUtilities.GetAdminComponent(context, adminReceiverType);

            // On older releases DownloadProvider can share its process with MTP. Restore
            // it before bringing up document providers that may start that process.
            Restore("downloads", () =>
                ResolveDocumentsProvider(packages, "com.android.providers.downloads.documents", "downloads"));
            Restore("media", () =>
                ResolveDocumentsProvider(packages, "com.android.providers.media.documents", "media"));
            Restore("local documents", () =>
                ResolveDocumentsProvider(packages, "com.android.externalstorage.documents"));
            Restore("document picker", () => ResolveDocumentPicker(packages, Firmware)?.Package);
            Restore("NFC", () => ResolveNfc(packages, users));
            Restore("WebView", () => ResolveWebView(packages, context.Resources));

            Policy.PackageState? ReadPackage(string name)
            {
                using var app = packages.GetApplicationInfo(name, IncludingDisabled);
                if (app is null) return null;
                var installed = (app.Flags & ApplicationInfoFlags.Installed) != 0;
                return new Policy.PackageState(
                    IsSystem: (app.Flags & (ApplicationInfoFlags.System | ApplicationInfoFlags.UpdatedSystemApp)) != 0,
                    Installed: installed,
                    Enabled: app.Enabled,
                    Suspended: (app.Flags & ApplicationInfoFlags.Suspended) != 0,
                    Hidden: !installed && manager.IsApplicationHidden(admin, name));
            }

            void Restore(string component, Func<string?> resolve)
            {
                try
                {
                    // The manual clone path also unhides packages. Never use it for automatic recovery.
                    var result = Policy.EnsureComponent(managed, owner, resolve, ReadPackage,
                        name => manager.EnableSystemApp(admin, name));
                    if (result == Policy.Result.Installed)
                        Log.Info(Tag, $"Restored the system {component} package in the work profile.");
                    else if (result == Policy.Result.NotConfirmed)
                        Log.Warn(Tag, $"Android did not confirm the work profile {component} installation.");
                }
                catch (Exception exception) when (IsRecoverable(exception))
                {
                    Log.Warn(Tag, $"Could not restore work profile {component}: {exception.Message}");
                }
            }
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            Log.Warn(Tag, $"Could not check work profile system components: {exception.Message}");
        }
    }

    private static bool IsRecoverable(Exception exception) =>
        AndroidRecoverableException.IsMatch(exception)
        || exception is Java.Lang.RuntimeException or PackageManager.NameNotFoundException
            or System.Xml.XmlException or Java.IO.IOException or Org.XmlPull.V1.XmlPullParserException;

    private static string? ResolveNfc(PackageManager packages, UserManager users)
    {
        if (!packages.HasSystemFeature(PackageManager.FeatureNfc)
            || OperatingSystem.IsAndroidVersionAtLeast(35)
            && users.HasUserRestriction(UserManager.DisallowNearFieldCommunicationRadio))
            return null;

        var holders = packages.GetPackagesHoldingPermissions([Policy.DispatchNfc], IncludingDisabled);
        if (holders is null) return null;
        return Policy.SinglePackage(holders.Where(IsService).Select(p => p.PackageName!));

        bool IsService(PackageInfo holder)
        {
            if (holder.SharedUserId != "android.uid.nfc" || holder.PackageName is not { } name) return false;
            using var info = packages.GetPackageInfo(name, IncludingDisabled | PackageInfoFlags.Permissions);
            return Policy.IsNfcService(info?.SharedUserId, info?.RequestedPermissions);
        }
    }

    private static string? ResolveDocumentsProvider(PackageManager packages, string authority, string? store = null)
    {
        using var documents = packages.ResolveContentProvider(authority, Firmware);
        if (documents is not { Enabled: true, Exported: true, ReadPermission: Policy.ManageDocuments,
                WritePermission: Policy.ManageDocuments, PackageName: { } package }) return null;
        if (store is null) return package;

        // For downloads and media, require the actual data store in the same package.
        using var provider = packages.ResolveContentProvider(store, Firmware);
        return provider is { Enabled: true, Exported: true } && provider.PackageName == package ? package : null;
    }

    // Resolve at most once per launch, and only if another window actually appears.
    public static Func<string, string, bool> CreateDocumentPickerCheck(PackageManager? packages)
    {
        var picker = new Lazy<Policy.Picker?>(() =>
        {
            try
            {
                return packages is null ? null : ResolveDocumentPicker(packages, PackageInfoFlags.MatchSystemOnly);
            }
            catch (Exception exception) when (IsRecoverable(exception))
            {
                Log.Warn(Tag, $"Could not identify the system document picker: {exception.Message}");
                return null;
            }
        });
        return (package, activity) => picker.Value is { } match
            && package == match.Package && match.Activities.Contains(activity);
    }

    private static Policy.Picker? ResolveDocumentPicker(PackageManager packages, PackageInfoFlags flags)
    {
        return Policy.DocumentPicker(Handlers(Intent.ActionOpenDocument), Handlers(Intent.ActionCreateDocument),
            Handlers(Intent.ActionOpenDocumentTree), CanManageDocuments);

        bool CanManageDocuments(string name)
        {
            using var info = packages.GetPackageInfo(name, flags | PackageInfoFlags.Permissions);
            // Some builds grant MANAGE_DOCUMENTS through the system role only after installation.
            return info?.RequestedPermissions?.Contains(Policy.ManageDocuments) == true;
        }

        List<Policy.Handler> Handlers(string action)
        {
            using var intent = new Intent(action);
            if (action != Intent.ActionOpenDocumentTree)
            {
                intent.AddCategory(Intent.CategoryOpenable);
                intent.SetType("*/*");
            }
            var matches = new List<Policy.Handler>();
            foreach (var entry in packages.QueryIntentActivities(intent, flags | PackageInfoFlags.MatchDefaultOnly) ?? [])
            {
                if (entry.ActivityInfo is { Enabled: true, Exported: true, PackageName: { } package, Name: { } activity } info
                    && !AndroidSystemApi.IsCrossProfileIntentForwarder(entry))
                    matches.Add(new Policy.Handler(package, activity, info.TargetActivity));
            }
            return matches;
        }
    }

    private static string? ResolveWebView(PackageManager packages, Resources? resources)
    {
        // The framework may report no current provider if its APK is missing for even one user.
        if (!packages.HasSystemFeature(PackageManager.FeatureWebview) || WebView.CurrentWebViewPackage is not null)
            return null;

        // This firmware resource is optional. Never infer a provider from library metadata alone.
        if (resources is null) return null;
        var id = resources.GetIdentifier("config_webview_packages", "xml", "android");
        if (id == 0) return null;
        using var config = resources.GetXml(id);
        var name = config is null ? null : Policy.DefaultWebViewPackage(config);
        if (name is null) return null;
        using var app = packages.GetApplicationInfo(name, IncludingDisabled | PackageInfoFlags.MetaData);
        if (string.IsNullOrWhiteSpace(app?.MetaData?.GetString("com.android.webview.WebViewLibrary"))) return null;

        // A browser can also implement WebView. Exclude both launchers and web link handlers,
        // including disabled activities that would be missed by GetLaunchIntentForPackage.
        using var launcher = new Intent(Intent.ActionMain);
        launcher.AddCategory(Intent.CategoryLauncher);
        launcher.SetPackage(name);
        using var browser = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse("https://example.com/"));
        browser.AddCategory(Intent.CategoryBrowsable);
        browser.SetPackage(name);
        return packages.QueryIntentActivities(launcher, IncludingDisabled)?.Count == 0
               && packages.QueryIntentActivities(browser, IncludingDisabled)?.Count == 0 ? name : null;
    }
}
