using Agnosia.Android.Commands.Handlers;
using Agnosia.Android.Services;
using Android.App.Admin;
using Android.Content;
using Android.Content.PM;

namespace Agnosia.Android.Packages;

public static partial class AndroidAppInventoryApi
{
    internal static WidgetPackageInfo[] QueryWidgetApps(Context context, PackageManager packageManager,
        DevicePolicyManager policyManager, ComponentName admin, IReadOnlyList<string>? knownPackages,
        HiddenAppSessionStoreState state, CancellationToken token)
    {
        var apps = QueryApplicationInventory(context, packageManager, policyManager, admin, knownPackages, token);
        var awaiting = state.GetPackagesAwaitingHide();
        var pending = state.PendingHides.Select(p => p.Session.PackageName).ToHashSet(StringComparer.Ordinal);
        var failed = state.PendingHides.Where(p => p.FailedAttempts > 0)
            .Select(p => p.Session.PackageName).ToHashSet(StringComparer.Ordinal);
        var result = new List<WidgetPackageInfo>();
        foreach (var app in apps)
        {
            token.ThrowIfCancellationRequested();
            var package = app.PackageName;
            if (string.IsNullOrWhiteSpace(package) || package.Length > 255 || package == context.PackageName
                || AndroidWorkProfilePackageClassifier.IsSystemApp(app)) continue;

            // Fail the snapshot if policy cannot be read. An unknown state must not appear as Android-managed.
            var hidden = policyManager.IsApplicationHidden(admin, package);
            var installed = (app.Flags & ApplicationInfoFlags.Installed) != 0;
            if ((!installed && !hidden)
                || !PackageLaunchability.CanLaunch(installed || hidden, new AndroidPackageLaunchQuery(packageManager, package)))
                continue;
            if (!TryGetPackageIdentity(packageManager, package, out var identity))
                throw new PackageInventoryUnavailableException();

            var label = packageManager.GetApplicationLabel(app)?.ToString();
            if (string.IsNullOrWhiteSpace(label)) label = package;
            if (label.Length > 128)
            {
                var length = char.IsHighSurrogate(label[127]) ? 127 : 128;
                label = label[..length];
            }
            result.Add(new WidgetPackageInfo(package, label, identity.VersionCode, hidden,
                awaiting.Contains(package), pending.Contains(package), failed.Contains(package),
                state.GetPersistedLaunchId(package)));
            if (result.Count > QueryWidgetAppsCommandHandler.MaxApps) throw new PackageInventoryUnavailableException();
        }
        return result.DistinctBy(a => a.PackageName, StringComparer.Ordinal)
            .OrderBy(a => a.PackageName, StringComparer.Ordinal).ToArray();
    }
}
