namespace Agnosia.Android.Packages;

internal sealed class PackagePermissionSnapshot
{
    private const int RequestedPermissionGrantedFlag = 2;

    public PackagePermissionSnapshot(IList<string>? requested, IList<int>? flags)
    {
        // PackageInfo exposes Java arrays. Read them once for this package inspection.
        Requested = requested?.ToArray() ?? [];
        Flags = flags?.ToArray() ?? [];

        var count = Math.Min(Requested.Length, Flags.Length);
        var granted = new List<string>();
        var denied = new List<string>();
        for (var index = 0; index < count; index++)
        {
            var permission = Requested[index];
            if (string.IsNullOrWhiteSpace(permission)) continue;

            var isGranted = (Flags[index] & RequestedPermissionGrantedFlag) != 0;
            (isGranted ? granted : denied).Add(permission);
        }

        Granted = granted;
        Denied = denied;
    }

    public string[] Requested { get; }
    public int[] Flags { get; }
    public IReadOnlyList<string> Granted { get; }
    public IReadOnlyList<string> Denied { get; }
}
