using System.IO.Compression;
using System.Text;
using Agnosia.Android.Permissions;
using Agnosia.Android.Permissions.Apk;
using Agnosia.Models;
using Xunit;

namespace Agnosia.Unit.AndroidApi.Permissions;

public sealed class ApkPrivacyScannerTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("agnosia-risk-").FullName;
    private readonly HashSet<string> _known = new(StringComparer.Ordinal) { "test.vpn" };

    private string MultiDex(int count, bool includeLibrary = false)
    {
        var simple = DexPrivacyReaderTests.Build("Landroid/content/pm/PackageManager;", "getPackageInfo", [0x000e]);
        var lookup = DexPrivacyReaderTests.Build("Landroid/content/pm/PackageManager;", "getInstalledPackages",
            [0x106e, 1, 0, 0x000e]);
        var path = Archive(Manifest());
        using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
        for (int i = 1; i <= count; i++)
        {
            using var stream = zip.CreateEntry(i == 1 ? "classes.dex" : $"classes{i}.dex").Open();
            stream.Write(i == count ? lookup : simple);
        }
        if (includeLibrary)
        {
            using var stream = zip.CreateEntry("lib/arm64-v8a/libtest.so").Open();
            stream.Write([1, 2, 3]);
        }
        return path;
    }

    [Fact]
    public void Resumes_across_processes_and_splits_without_double_counting_or_extracting_libraries()
    {
        var revision = new ApkRevision("test.slices", 1, 2, "v1", [MultiDex(32, true), MultiDex(2, true)], []);
        var token = TestContext.Current.CancellationToken;
        var first = new ApkInspectionStore(_directory).Inspect(revision, _known, true, () => true, token)!;
        Assert.Equal(ApkCheckState.Partial, first.Evidence.CodeState);
        Assert.True(first.Evidence.Coverage is { DexRead: 32, DexFiles: 34, NativeFiles: 2, HasMore: true });
        Assert.Equal(1, first.Evidence.Resume!.Part);
        var reopened = new ApkInspectionStore(_directory);
        Assert.Throws<OperationCanceledException>(() =>
            reopened.Inspect(revision, _known, true, () => true, new CancellationToken(true)));
        Assert.Equal(first.Evidence.Resume, reopened.Find(revision)!.Evidence.Resume);
        var after = reopened.Inspect(revision, _known, true, () => true, token)!;
        Assert.Null(after.Evidence.Resume);
        Assert.True(after.Evidence.Coverage is { DexRead: 34, DexFiles: 34, NativeFiles: 2,
            NativeInspected: 0, HasMore: false, Gaps: ApkCoverageGap.None });
        Assert.Equal(ApkCheckState.Checked, after.Evidence.CodeState);
        Assert.Equal(ApkCheckState.Checked, after.Evidence.ManifestState);
        Assert.Equal(["test.vpn"], after.Evidence.VpnTargets);
        Assert.True(after.Evidence.Code.HasFlag(DexSignals.PackageList));
        Assert.Same(after, reopened.Inspect(revision, _known, true, () => true, token));
        Assert.Equal(3, Directory.GetFiles(_directory).Length);
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void Missing_source_paths_are_not_reported_as_an_app_without_code()
    {
        var result = ApkPrivacyScanner.Scan([], _known, true, TestContext.Current.CancellationToken);
        Assert.Equal(ApkCheckState.Unavailable, result.CodeState);
        Assert.Equal(ApkCoverageGap.ReadError, result.Coverage!.Gaps);
        Assert.True(result.TransientFailure);
    }

    [Fact]
    public void One_unreadable_library_does_not_hide_the_next_one()
    {
        var path = MultiDex(1);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            using (var first = archive.CreateEntry("lib/x86_64/bad.so").Open()) first.Write([1, 2]);
            using var second = archive.CreateEntry("lib/x86_64/good.so").Open();
            second.Write(ElfPrivacyReaderTests.Image(true, false));
        }
        var data = File.ReadAllBytes(path);
        var header = data.AsSpan().LastIndexOf("lib/x86_64/bad.so"u8) - 46;
        data[header + 10] = 99;
        File.WriteAllBytes(path, data);
        var result = ApkPrivacyScanner.Scan([path], _known, true, TestContext.Current.CancellationToken);
        Assert.Equal(ApkCheckState.Checked, result.CodeState);
        Assert.True(result.Coverage is { NativeFiles: 2, NativeInspected: 1, HasJavaBindings: true });
    }

    [Fact]
    public void Repeated_timeout_only_skips_the_stalled_dex_and_keeps_the_reason()
    {
        var path = MultiDex(3);
        // In this archive the manifest is entry 0. The first DEX completed, the second timed out twice.
        var retry = ApkScanCursor.AfterDexTimeout(null, 0, 2, 1, true);
        Assert.Equal(2, retry.Entry);
        var skip = ApkScanCursor.AfterDexTimeout(retry, 0, 2, 2, true);
        Assert.Equal(3, skip.Entry);
        var previous = new ApkEvidence
        {
            Resume = skip,
            Coverage = new() { DexFiles = 3, DexRead = 1, HasMore = true, Gaps = ApkCoverageGap.Timeout }
        };
        var result = ApkPrivacyScanner.Scan([path], _known, true, TestContext.Current.CancellationToken,
            previous: previous);
        Assert.Equal(ApkCheckState.LimitReached, result.CodeState);
        Assert.True(result.Code.HasFlag(DexSignals.PackageList));
        Assert.True(result.Coverage is { DexRead: 2, DexFiles: 3, HasMore: false, Gaps: ApkCoverageGap.Timeout });
        Assert.Null(result.Resume);
    }

    [Fact]
    public void Interrupted_inventory_recounts_files_but_does_not_repeat_complete_dex()
    {
        var path = MultiDex(33, true);
        var token = TestContext.Current.CancellationToken;
        var first = ApkPrivacyScanner.Scan([path], _known, true, token);
        var timeout = ApkPrivacyScanner.Scan([path], _known, true, new CancellationToken(true),
            CancellationToken.None, previous: first);
        Assert.True(timeout.Coverage is { HasMore: true, Gaps: ApkCoverageGap.Timeout, DexRead: 32 });
        var recounted = ApkPrivacyScanner.Scan([path], _known, true, token, previous: timeout with
        {
            Resume = timeout.Resume! with { Recount = true }
        });
        Assert.True(recounted.Coverage is { HasMore: false, DexRead: 33, DexFiles: 33,
            NativeFiles: 1, Gaps: ApkCoverageGap.None });
        Assert.Equal(ApkCheckState.Checked, recounted.CodeState);
        var stalled = ApkPrivacyScanner.Scan([path], _known, true, new CancellationToken(true),
            CancellationToken.None, previous: timeout);
        Assert.Null(stalled.Resume);
        Assert.Equal(ApkCheckState.LimitReached, stalled.CodeState);
        Assert.False(stalled.TransientFailure);
    }

    [Fact]
    public void Later_slice_contributes_new_findings_and_incompatible_revisions_restart()
    {
        var revision = new ApkRevision("test.slices", 1, 2, "v1", [MultiDex(33)], []);
        var store = new ApkInspectionStore(_directory);
        var token = TestContext.Current.CancellationToken;
        var first = store.Inspect(revision, _known, true, () => true, token)!;
        Assert.False(first.Evidence.Code.HasFlag(DexSignals.PackageList));
        var switched = store.Inspect(revision, new HashSet<string>(), true, () => true, token)!;
        Assert.Empty(switched.Evidence.VpnTargets);
        Assert.Equal(first.Evidence.Resume, switched.Evidence.Resume);
        var final = store.Inspect(revision, new HashSet<string>(), true, () => true, token)!;
        Assert.True(final.Evidence.Code.HasFlag(DexSignals.PackageList));
        Assert.Equal(33, final.Evidence.Coverage!.DexRead);
        var pending = store.Inspect(revision, _known, true, () => true, token)!;
        Assert.NotNull(pending.Evidence.Resume);
        var updated = revision with { Id = "v2", Updated = 3, Paths = [MultiDex(1)] };
        var actual = store.Inspect(updated, _known, true, () => true, token)!;
        Assert.Equal(1, actual.Evidence.Coverage!.DexRead);
        Assert.Equal(ApkCheckState.Checked, actual.Evidence.CodeState);
    }

    [Fact]
    public void Hard_limit_terminates_and_only_transient_errors_are_retried()
    {
        var revision = new ApkRevision("test.cap", 1, 2, "v1", [MultiDex(161)], []);
        var store = new ApkInspectionStore(_directory);
        var token = TestContext.Current.CancellationToken;
        ApkInspection? result = null;
        for (int i = 0; i < 5; i++)
            result = store.Inspect(revision, _known, true, () => true, token);
        Assert.True(result!.Evidence.Coverage is { DexRead: 160, DexFiles: 161, HasMore: false,
            Gaps: ApkCoverageGap.CodeLimit });
        Assert.Equal(ApkCheckState.LimitReached, result.Evidence.CodeState);
        var later = result with { CheckedAt = DateTimeOffset.UtcNow.AddHours(-1) };
        Assert.False(later.ShouldRetry);
        var interrupted = later with { Evidence = later.Evidence with { TransientFailure = true } };
        Assert.True(interrupted.ShouldRetry);
        Assert.False((interrupted with { RetryCount = 2 }).ShouldRetry);
    }

    [Fact]
    public async Task A_continuation_is_queued_behind_other_packages()
    {
        var store = new ApkInspectionStore(_directory);
        var token = TestContext.Current.CancellationToken;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        using var release = new ManualResetEventSlim();
        var passes = 0;
        Assert.True(store.TryQueueInspection("large", () =>
        {
            order.Add("large");
            release.Wait(token);
            if (passes++ == 0) return true;
            done.TrySetResult();
            return false;
        }));
        Assert.True(store.TryQueueInspection("small", () => { order.Add("small"); return false; }));
        release.Set();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Equal(["large", "small", "large"], order);
    }

    [Fact]
    public void Reads_binary_xml_and_keeps_targets_if_dex_or_a_split_is_unreadable()
    {
        var path = Archive(Manifest(), [0, 1, 2, 3]);
        var fast = ApkPrivacyScanner.Scan([path], _known, false, TestContext.Current.CancellationToken);
        Assert.Equal(ApkCheckState.Checked, fast.ManifestState);
        Assert.Equal(ApkCheckState.NotChecked, fast.CodeState);
        Assert.Equal(["test.vpn"], fast.VpnTargets);
        Assert.True(fast.QueriesVpnServices);
        var deep = ApkPrivacyScanner.Scan([path, path + ".missing"], _known, true, TestContext.Current.CancellationToken);
        Assert.Equal(ApkCheckState.Partial, deep.ManifestState);
        Assert.Equal(ApkCheckState.Unavailable, deep.CodeState);
        Assert.Equal(fast.VpnTargets, deep.VpnTargets);
        Assert.False(deep.Code.HasFlag(DexSignals.Protected));
    }

    [Fact]
    public void Own_package_is_not_a_vpn_target_even_if_it_is_in_the_profile()
    {
        var path = Archive(Manifest(), [0, 1, 2, 3]);
        var result = ApkPrivacyScanner.Scan([path], _known, true, TestContext.Current.CancellationToken,
            ownPackage: "test.vpn");
        Assert.Equal(ApkCheckState.Checked, result.ManifestState);
        Assert.Empty(result.VpnTargets);
        Assert.Empty(result.CodeVpnTargets);
        Assert.True(result.QueriesVpnServices);
    }

    [Fact]
    public void A_dex_marked_encrypted_does_not_hide_the_manifest()
    {
        var path = Archive(Manifest(), [0, 1]);
        var data = File.ReadAllBytes(path);
        var entry = data.AsSpan().LastIndexOf("PK\x03\x04"u8);
        var directory = data.AsSpan().LastIndexOf("PK\x01\x02"u8);
        data[entry + 6] |= 1;
        data[directory + 8] |= 1;
        File.WriteAllBytes(path, data);
        var result = ApkPrivacyScanner.Scan([path], _known, true, TestContext.Current.CancellationToken);
        Assert.Equal(ApkCheckState.Protected, result.CodeState);
        Assert.Equal(ApkCheckState.Checked, result.ManifestState);
        Assert.Equal(["test.vpn"], result.VpnTargets);
    }

    [Fact]
    public void Fails_closed_for_zero_length_chunks_and_oversized_string_counts()
    {
        var data = Manifest();
        var start = 8 + BitConverter.ToInt32(data, 12);
        BitConverter.GetBytes(0).CopyTo(data, start + 4);
        Assert.Throws<InvalidDataException>(() => ApkManifestReader.Read(data, TestContext.Current.CancellationToken));
        BitConverter.GetBytes(int.MaxValue).CopyTo(data, 16);
        Assert.Throws<InvalidDataException>(() => ApkManifestReader.Read(data, TestContext.Current.CancellationToken));
        Assert.Equal(ApkCheckState.Unavailable, ApkPrivacyScanner.Scan([Archive(data)], _known, false, TestContext.Current.CancellationToken).ManifestState);
    }

    [Fact]
    public void Scan_budget_is_distinct_from_user_cancellation()
    {
        var path = Archive(Manifest());
        var stopped = new CancellationToken(true);
        Assert.Throws<OperationCanceledException>(() => ApkPrivacyScanner.Scan([path], _known, true, stopped));
        var partial = ApkPrivacyScanner.Scan([path], _known, true, stopped, CancellationToken.None);
        Assert.Equal(ApkCheckState.LimitReached, partial.CodeState);
        Assert.Equal(ApkCheckState.LimitReached, partial.ManifestState);
    }

    [Fact]
    public void Caches_across_restarts_and_rejects_a_replaced_package_before_commit()
    {
        var path = Archive(Manifest());
        var first = new ApkRevision("test.package", 20, 30, "one", [path], ["android.permission.READ_CONTACTS"]);
        var second = first with { Updated = 40, Id = "two", Permissions = ["android.permission.CAMERA"] };
        var store = new ApkInspectionStore(_directory);
        Assert.NotNull(store.Inspect(first, _known, false, () => true, TestContext.Current.CancellationToken));
        var reopened = new ApkInspectionStore(_directory);
        Assert.Equal(["test.vpn"], reopened.Find(first)!.Evidence.VpnTargets);
        Assert.Null(reopened.Find(second));
        var current = 0;
        Assert.Null(reopened.Inspect(second, _known, true, () => ++current == 1, TestContext.Current.CancellationToken));
        Assert.NotNull(reopened.Find(first));
        Assert.NotNull(reopened.Inspect(second, _known, false, () => true, TestContext.Current.CancellationToken));
        Assert.Null(reopened.Inspect(first, _known, false, () => false, TestContext.Current.CancellationToken));
        Assert.Equal(["android.permission.CAMERA"], reopened.Find(second)!.AddedPermissions);
        var result = reopened.Inspect(second, _known, true, () => true, TestContext.Current.CancellationToken)!;
        Assert.Equal(["android.permission.CAMERA"], result.AddedPermissions);
        Assert.NotEqual(ApkCheckState.NotChecked, result.Evidence.CodeState);
        Assert.Null(reopened.Find(first));
    }

    [Fact]
    public void Deep_scan_rechecks_unmodified_apk_after_profile_vpn_clients_change()
    {
        var revision = new ApkRevision("test.package", 20, 30, "one", [Archive(Manifest())], []);
        var store = new ApkInspectionStore(_directory);
        var token = TestContext.Current.CancellationToken;
        var before = store.Inspect(revision, new HashSet<string>(), true, () => true, token)!;
        Assert.Empty(before.Evidence.VpnTargets);
        var after = store.Inspect(revision, _known, true, () => true, token)!;
        Assert.Equal(["test.vpn"], after.Evidence.VpnTargets);
        Assert.Empty(after.Changes);
        Assert.Same(after, store.Inspect(revision, new HashSet<string>(), false, () => true, token));
    }

    [Fact]
    public void Updates_only_compare_vpn_targets_known_during_both_inspections()
    {
        var revision = new ApkRevision("test.package", 1, 2, "v1", [], []);
        var baseline = new ApkEvidence { ManifestState = ApkCheckState.Checked };
        var old = ApkInspection.Create(revision, baseline, null, "profile");
        var next = revision with { Updated = 3, Id = "v2" };
        var added = ApkInspection.Create(next, baseline with { VpnTargets = ["test.vpn"] }, old, "built-in", _known);
        Assert.Contains(PrivacySignal.NewVpnTargets, added.Changes);
        var unrelated = ApkInspection.Create(next, baseline with { VpnTargets = ["newly.installed"] }, old, "updated", _known);
        Assert.DoesNotContain(PrivacySignal.NewVpnTargets, unrelated.Changes);
    }

    [Fact]
    public void Keeps_update_evidence_between_manifest_and_code_without_inventing_reinstall_changes()
    {
        var version = new ApkRevision("test.package", 10, 20, "one", [], []);
        var original = new ApkEvidence { ManifestState = ApkCheckState.Checked, CodeState = ApkCheckState.Checked };
        var before = ApkInspection.Create(version, original, null);
        var update = version with { Id = "two", Updated = 30, Permissions = ["android.permission.CAMERA"] };
        var summary = ApkInspection.Create(update, original with
        {
            VpnTargets = ["test.vpn"], CodeState = ApkCheckState.NotChecked
        }, before);
        var after = ApkInspection.Create(update, new ApkEvidence
        {
            CodeState = ApkCheckState.Checked, Code = DexSignals.DynamicCode, ManifestState = ApkCheckState.Unavailable
        }, summary);
        Assert.Contains(PrivacySignal.NewVpnTargets, after.Changes);
        Assert.Contains(PrivacySignal.NewCodeLoading, after.Changes);
        Assert.Equal(["test.vpn"], after.Evidence.VpnTargets);
        Assert.Equal(["android.permission.CAMERA"], after.AddedPermissions);
        var reinstall = ApkInspection.Create(update with { Id = "three", FirstInstalled = 30 }, after.Evidence, before);
        Assert.Empty(reinstall.AddedPermissions);
        Assert.Empty(reinstall.Changes);
    }

    [Fact]
    public void Cached_code_requires_a_new_check_only_when_the_profile_vpn_set_changes()
    {
        var inspection = ApkInspection.Create(new ApkRevision("test.app", 1, 2, "v1", [], []),
            new ApkEvidence { ManifestState = ApkCheckState.Checked, CodeState = ApkCheckState.Checked },
            null, ApkInspection.IdentifyTargets(new HashSet<string> { "vpn.one", "vpn.two" }));
        Assert.False(inspection.HasDifferentTargets(ApkInspection.IdentifyTargets(new HashSet<string> { "vpn.two", "vpn.one" })));
        Assert.True(inspection.HasDifferentTargets(ApkInspection.IdentifyTargets(new HashSet<string> { "vpn.two" })));
        Assert.True(inspection.HasDifferentTargets(ApkInspection.IdentifyTargets(new HashSet<string> { "vpn.one", "vpn.two", "other" })));
    }

    [Fact]
    public void Fast_update_preserves_profile_baseline_until_deep_scan()
    {
        var version = new ApkRevision("test.package", 10, 20, "one", [], []);
        var original = new ApkEvidence
        {
            ManifestState = ApkCheckState.Checked, CodeState = ApkCheckState.Checked, VpnTargets = ["old.vpn"]
        };
        var before = ApkInspection.Create(version, original, null, "profile-before");
        var update = version with { Id = "two", Updated = 30 };
        var fast = ApkInspection.Create(update, original with
        {
            VpnTargets = [], CodeState = ApkCheckState.NotChecked
        }, before, "built-in");
        Assert.NotNull(fast.PreviousVpnTargets);
        Assert.Equal(["old.vpn"], fast.PreviousVpnTargets);
        Assert.DoesNotContain(PrivacySignal.NewVpnTargets, fast.Changes);

        var deep = ApkInspection.Create(update, original with
        {
            VpnTargets = ["old.vpn", "added.vpn", "newly.installed"]
        }, fast, "profile-after", new HashSet<string>(StringComparer.Ordinal) { "old.vpn", "added.vpn" });
        Assert.Contains(PrivacySignal.NewVpnTargets, deep.Changes);
        Assert.Null(deep.PreviousVpnTargets);

        var newlyInstalledOnly = ApkInspection.Create(update, original with
        {
            VpnTargets = ["old.vpn", "newly.installed"]
        }, fast, "profile-after", new HashSet<string>(StringComparer.Ordinal) { "old.vpn" });
        Assert.DoesNotContain(PrivacySignal.NewVpnTargets, newlyInstalledOnly.Changes);
    }

    private string Archive(byte[] manifest, byte[]? dex = null)
    {
        var path = Path.Combine(_directory, Guid.NewGuid() + ".apk");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var output = zip.CreateEntry("AndroidManifest.xml").Open()) output.Write(manifest);
        if (dex is not null)
        {
            using var output = zip.CreateEntry("classes.dex").Open();
            output.Write(dex);
        }
        return path;
    }

    // Minimal binary Android XML with one exact package, one service query and an unrelated activity.
    [Theory]
    [InlineData("android.intent.category.APP_CALCULATOR", true, false, true)]
    [InlineData("android.intent.category.APP_MAPS", true, true, false)]
    [InlineData("android.intent.category.APP_CALCULATOR", false, false, false)]
    [InlineData("android.intent.category.APP_MAPS", false, false, false)]
    [InlineData("other.APP_CALCULATOR", true, false, false)]
    public void Category_and_main_action_must_belong_to_the_same_activity_filter(
        string category, bool sameFilter, bool maps, bool calculator)
    {
        var result = ApkPrivacyScanner.Scan([Archive(Manifest(category, sameFilter))], _known, false,
            TestContext.Current.CancellationToken);
        Assert.Equal(ApkCheckState.Checked, result.ManifestState);
        Assert.Equal(maps, result.HasMapIntent);
        Assert.Equal(calculator, result.HasCalculatorIntent);
    }

    private static byte[] Manifest(string? category = null, bool sameFilter = false)
    {
        string[] strings = ["manifest", "queries", "package", "name", "test.vpn", "intent", "action",
            "android.net.VpnService", "http://schemas.android.com/apk/res/android", "application", "activity",
            "intent-filter", "category", category ?? "unused", "android.intent.action.MAIN"];
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write(0x00080003);
        writer.Write(0);
        writer.Write(0x001c0001);
        writer.Write(0);
        writer.Write(strings.Length);
        writer.Write(0L);
        writer.Write(28 + 4 * strings.Length);
        writer.Write(0);
        var offset = 0;
        foreach (var text in strings)
        {
            writer.Write(offset);
            offset += 4 + 2 * text.Length;
        }
        foreach (var text in strings)
        {
            writer.Write((ushort)text.Length);
            writer.Write(Encoding.Unicode.GetBytes(text));
            writer.Write((ushort)0);
        }
        while (output.Position % 4 != 0) writer.Write((byte)0);
        var poolEnd = (int)output.Position;
        output.Position = 12;
        writer.Write(poolEnd - 8);
        output.Position = poolEnd;
        void Tag(int index, bool end = false, int value = -1)
        {
            writer.Write(end ? 0x00100103 : 0x00100102);
            writer.Write(end ? 24 : value < 0 ? 36 : 56);
            writer.Write(0L);
            writer.Write(-1);
            writer.Write(index);
            if (end) return;
            writer.Write(0x00140014);
            writer.Write(value < 0 ? 0 : 1);
            writer.Write(0);
            if (value < 0) return;
            writer.Write(8);
            writer.Write(3);
            writer.Write(value);
            writer.Write(0x03000008);
            writer.Write(value);
        }
        Tag(0); Tag(1); Tag(2, value: 4); Tag(2, true); Tag(5); Tag(6, value: 7);
        Tag(6, true); Tag(5, true); Tag(1, true); Tag(9); Tag(10, value: 4);
        if (category != null)
        {
            Tag(11); Tag(12, value: 13); Tag(12, true);
            if (!sameFilter) { Tag(11, true); Tag(11); }
            Tag(6, value: 14); Tag(6, true); Tag(11, true);
        }
        Tag(10, true); Tag(9, true); Tag(0, true);
        output.Position = 4;
        writer.Write((int)output.Length);
        return output.ToArray();
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
