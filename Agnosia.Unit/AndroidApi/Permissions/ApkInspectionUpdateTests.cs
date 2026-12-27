using System.Text.Json;
using Agnosia.Android.Permissions;
using Agnosia.Android.Permissions.Apk;
using Agnosia.Models;
using Xunit;

namespace Agnosia.Unit.AndroidApi.Permissions;

public sealed class ApkInspectionUpdateTests
{
    private static readonly ApkRevision Initial = new("test.app", 10, 20, "v1", [],
        ["android.permission.CAMERA", "android.permission.RECORD_AUDIO"]);
    private static readonly ApkRevision Updated = Initial with
    {
        Id = "v2", Updated = 30, Permissions = ["android.permission.RECORD_AUDIO"]
    };
    private static ApkEvidence Checked(DexSignals code = DexSignals.None) => new()
    {
        ManifestState = ApkCheckState.Checked, CodeState = ApkCheckState.Checked, Code = code
    };

    [Fact]
    public void Target_sdk_migration_does_not_remove_a_declared_permission()
    {
        const string read = "android.permission.READ_EXTERNAL_STORAGE";
        var declared = PrivacyAssessment.DeclaredRequests([read, "android.permission.INTERNET"]);
        Assert.Equal([read], declared);
        Assert.Equal([read], PrivacyAssessment.RelevantRequests(declared, 33, 32));
        Assert.Empty(PrivacyAssessment.RelevantRequests(declared, 33, 33));
        var first = ApkInspection.Create(Initial with { Permissions = declared }, Checked(), null);
        var after = ApkInspection.Create(Updated with { Permissions = declared }, Checked(), first);
        Assert.Empty(after.RemovedPermissions);
        Assert.Empty(after.AddedPermissions);
    }

    [Fact]
    public void New_calls_and_removed_permissions_are_reported_only_after_an_update()
    {
        var code = DexSignals.Firebase | DexSignals.AndroidId | DexSignals.VpnLookup;
        var first = ApkInspection.Create(Initial, Checked(code), null, "targets");
        Assert.Empty(first.Changes);
        Assert.Empty(first.RemovedPermissions);

        var before = ApkInspection.Create(Initial, Checked(), null, "targets");
        var after = ApkInspection.Create(Updated, Checked(code), before, "targets");
        Assert.Contains(PrivacySignal.NewAnalytics, after.Changes);
        Assert.Contains(PrivacySignal.NewIdentifiers, after.Changes);
        Assert.Contains(PrivacySignal.NewVpnLookup, after.Changes);
        Assert.Equal(["android.permission.CAMERA"], after.RemovedPermissions);
        Assert.Empty(after.AddedPermissions);
    }

    [Fact]
    public void Update_baseline_survives_partial_scans_and_serialization()
    {
        var before = ApkInspection.Create(Initial, Checked(DexSignals.Firebase), null, "targets");
        var quick = ApkInspection.Create(Updated, Checked() with { CodeState = ApkCheckState.NotChecked },
            before, "targets");
        Assert.Empty(quick.Changes);
        var partial = ApkInspection.Create(Updated, Checked(DexSignals.AndroidId) with
        {
            CodeState = ApkCheckState.Partial
        }, quick, "targets");
        Assert.Contains(PrivacySignal.NewIdentifiers, partial.Changes);
        Assert.DoesNotContain(PrivacySignal.NewAnalytics, partial.Changes);
        var restored = JsonSerializer.Deserialize(JsonSerializer.Serialize(partial, ApkInspectionJson.Default.ApkInspection),
            ApkInspectionJson.Default.ApkInspection)!;
        var complete = ApkInspection.Create(Updated, Checked(DexSignals.Firebase | DexSignals.AndroidId | DexSignals.Mixpanel),
            restored, "targets");
        Assert.Contains(PrivacySignal.NewAnalytics, complete.Changes);
        Assert.Contains(PrivacySignal.NewIdentifiers, complete.Changes);
        Assert.Equal(["android.permission.CAMERA"], complete.RemovedPermissions);
        Assert.Null(complete.PreviousCodeSignals);
    }

    [Fact]
    public void Incomplete_previous_scan_and_reinstall_do_not_create_code_changes()
    {
        var partial = ApkInspection.Create(Initial, Checked() with { CodeState = ApkCheckState.Partial }, null, "targets");
        var after = ApkInspection.Create(Updated, Checked(DexSignals.Firebase | DexSignals.AndroidId | DexSignals.VpnLookup),
            partial, "targets");
        Assert.DoesNotContain(PrivacySignal.NewAnalytics, after.Changes);
        Assert.DoesNotContain(PrivacySignal.NewIdentifiers, after.Changes);
        Assert.DoesNotContain(PrivacySignal.NewVpnLookup, after.Changes);

        var reinstall = ApkInspection.Create(Updated with { FirstInstalled = 30 }, Checked(DexSignals.Mixpanel), partial);
        Assert.Empty(reinstall.Changes);
        Assert.Empty(reinstall.RemovedPermissions);
    }

    [Fact]
    public void A_new_vpn_catalog_does_not_imply_a_new_lookup()
    {
        var before = ApkInspection.Create(Initial, Checked(), null, "old");
        var evidence = Checked(DexSignals.VpnLookup) with { CodeVpnTargets = ["new.vpn"] };
        var changedCatalog = ApkInspection.Create(Updated, evidence, before, "new",
            new HashSet<string>(StringComparer.Ordinal) { "built.in.vpn" });
        Assert.DoesNotContain(PrivacySignal.NewVpnLookup, changedCatalog.Changes);

        var known = ApkInspection.Create(Updated, evidence with { CodeVpnTargets = ["built.in.vpn"] }, before, "new",
            new HashSet<string>(StringComparer.Ordinal) { "built.in.vpn" });
        Assert.Contains(PrivacySignal.NewVpnLookup, known.Changes);
    }
}
