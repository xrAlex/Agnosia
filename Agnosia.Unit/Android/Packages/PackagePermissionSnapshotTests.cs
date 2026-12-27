using Agnosia.Android.Packages;
using Xunit;

namespace Agnosia.Unit.Android.Packages;

public sealed class PackagePermissionSnapshotTests
{
    [Fact]
    public void Snapshot_preserves_request_order_and_all_flags_when_the_source_changes()
    {
        string[] names = ["camera", "location", "microphone", "location"];
        int[] flags = [0, 2 | 4, 4, 2];

        var snapshot = new PackagePermissionSnapshot(names, flags);
        names[0] = "changed";
        flags[1] = 0;

        Assert.Equal(["camera", "location", "microphone", "location"], snapshot.Requested);
        Assert.Equal([0, 6, 4, 2], snapshot.Flags);
        Assert.Equal(["location", "location"], snapshot.Granted);
        Assert.Equal(["camera", "microphone"], snapshot.Denied);
    }

    [Fact]
    public void Missing_grant_flags_leave_the_permissions_unknown()
    {
        var snapshot = new PackagePermissionSnapshot(["camera", "location"], null);

        Assert.Equal(["camera", "location"], snapshot.Requested);
        Assert.Empty(snapshot.Granted);
        Assert.Empty(snapshot.Denied);
    }

    [Fact]
    public void Blank_entries_keep_their_index_and_unpaired_requests_are_not_denied()
    {
        var snapshot = new PackagePermissionSnapshot([" ", "camera", "location"], [2, 0]);

        Assert.Empty(snapshot.Granted);
        Assert.Equal(["camera"], snapshot.Denied);
        Assert.Equal([" ", "camera", "location"], snapshot.Requested);
    }

    [Fact]
    public void Excess_flags_and_missing_request_lists_are_ignored()
    {
        var snapshot = new PackagePermissionSnapshot(["camera"], [2, 0]);
        var missing = new PackagePermissionSnapshot(null, [2]);

        Assert.Equal(["camera"], snapshot.Granted);
        Assert.Empty(snapshot.Denied);
        Assert.Empty(missing.Requested);
        Assert.Empty(missing.Granted);
        Assert.Empty(missing.Denied);
    }
}
