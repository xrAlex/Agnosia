using System.Xml;

namespace Agnosia.Android.Platform;

internal static class WorkProfileSystemComponentPolicy
{
    internal const string DispatchNfc = "android.permission.DISPATCH_NFC_MESSAGE";
    internal const string ManageDocuments = "android.permission.MANAGE_DOCUMENTS";

    internal readonly record struct PackageState(
        bool IsSystem, bool Installed, bool Enabled, bool Suspended, bool Hidden);

    internal enum Result { Skipped, Installed, NotConfirmed }

    // Android can return several activities from the same package. Do not choose
    // between different firmware packages or follow an intent into another user.
    public static string? SinglePackage(IEnumerable<string> names)
    {
        string? selected = null;
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name) || name == "android") continue;
            if (selected is not null && selected != name) return null;
            selected = name;
        }
        return selected;
    }

    internal readonly record struct Handler(string Package, string Activity, string? Target = null);
    internal sealed record Picker(string Package, HashSet<string> Activities);

    public static Picker? DocumentPicker(
        IReadOnlyList<Handler> open, IReadOnlyList<Handler> create, IReadOnlyList<Handler> tree,
        Func<string, bool> canManageDocuments)
    {
        var packages = open.Select(x => x.Package)
            .Intersect(create.Select(x => x.Package), StringComparer.Ordinal)
            .Intersect(tree.Select(x => x.Package), StringComparer.Ordinal);
        var name = SinglePackage(packages.Where(p => p != "android" && canManageDocuments(p)));
        if (name is null) return null;

        // The resolver can return an activity-alias while UsageEvents reports its target.
        var activities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var handler in open.Concat(create).Concat(tree))
        {
            if (handler.Package != name) continue;
            activities.Add(handler.Activity);
            if (!string.IsNullOrWhiteSpace(handler.Target)) activities.Add(handler.Target);
        }
        return new Picker(name, activities);
    }

    public static string? DefaultWebViewPackage(XmlReader config)
    {
        var defaults = new List<string>();
        while (config.Read())
        {
            if (config.NodeType != XmlNodeType.Element) continue;
            if (config.Depth == 0 && config.Name != "webviewproviders") return null;
            // Android's compiled XML parser distinguishes null from an empty namespace.
            if (config.Depth != 1 || config.Name != "webviewprovider"
                || config.GetAttribute("availableByDefault", null) != "true") continue;
            var package = config.GetAttribute("packageName", null);
            if (string.IsNullOrWhiteSpace(package)) return null;
            defaults.Add(package);
        }
        return SinglePackage(defaults);
    }

    // A shared UID can give the same grants to a migration stub. Check the
    // service's own manifest as well as the system grant used to discover it.
    public static bool IsNfcService(string? sharedUserId, ICollection<string>? requestedPermissions) =>
        sharedUserId == "android.uid.nfc"
        && requestedPermissions?.Contains(DispatchNfc) == true
        && requestedPermissions.Contains("android.permission.NFC_HANDOVER_STATUS");

    public static Result EnsureComponent(
        bool isManagedProfile,
        bool isProfileOwner,
        Func<string?> resolve,
        Func<string, PackageState?> read,
        Action<string> enableSystemApp)
    {
        if (!isManagedProfile || !isProfileOwner) return Result.Skipped;
        var package = resolve();
        if (string.IsNullOrWhiteSpace(package) || package == "android") return Result.Skipped;

        if (read(package) is not
            { IsSystem: true, Installed: false, Enabled: true, Suspended: false, Hidden: false })
            return Result.Skipped;

        // DevicePolicyManager.enableSystemApp has no return value. Confirm the per-user install.
        enableSystemApp(package);
        return read(package) is { IsSystem: true, Installed: true } ? Result.Installed : Result.NotConfirmed;
    }
}
