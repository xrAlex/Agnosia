using Agnosia.Android.Permissions;
using Xunit;

namespace Agnosia.Unit.AndroidApi.Permissions;

public sealed class ApkInspectionStoreTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("agnosia-prune-").FullName;
    private static readonly HashSet<string> NoTargets = new(StringComparer.Ordinal);

    private static ApkRevision Revision(string package) => new(package, 1, 2, "v1", [], []);

    [Fact]
    public async Task Background_prune_removes_interrupted_writes_and_preserves_live_and_foreign_files()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new ApkInspectionStore(_directory);
        var revision = Revision("test.installed");
        Assert.NotNull(store.Inspect(revision, NoTargets, false, () => true, token));
        var live = Path.Combine(_directory, "test.installed.json");
        var original = File.ReadAllBytes(live);
        var interrupted = Path.Combine(_directory, "test.installed.json.tmp");
        var orphan = Path.Combine(_directory, "test.orphan.json.tmp");
        var foreign = Path.Combine(_directory, "notes.tmp");
        var foreignJson = Path.Combine(_directory, "notes.json.tmp");
        var nested = Directory.CreateDirectory(Path.Combine(_directory, "nested")).FullName;
        var nestedFile = Path.Combine(nested, "test.orphan.json.tmp");
        foreach (var file in new[] { interrupted, orphan, foreign, foreignJson, nestedFile })
            File.WriteAllText(file, "{");

        var reopened = new ApkInspectionStore(_directory);
        await reopened.QueuePrune(_ => true).WaitAsync(TimeSpan.FromSeconds(5), token);

        Assert.False(File.Exists(interrupted));
        Assert.False(File.Exists(orphan));
        Assert.True(File.Exists(foreign));
        Assert.True(File.Exists(foreignJson));
        Assert.True(File.Exists(nestedFile));
        Assert.Equal(original, File.ReadAllBytes(live));
        Assert.NotNull(reopened.Find(revision));
    }

    [Fact]
    public void Failed_move_removes_its_temporary_file_without_touching_the_destination()
    {
        var token = TestContext.Current.CancellationToken;
        var destination = Directory.CreateDirectory(Path.Combine(_directory, "test.blocked.json")).FullName;
        var sentinel = Path.Combine(destination, "keep.txt");
        File.WriteAllText(sentinel, "keep");
        var store = new ApkInspectionStore(_directory);

        Assert.NotNull(store.Inspect(Revision("test.blocked"), NoTargets, false, () => true, token));
        Assert.False(File.Exists(Path.Combine(_directory, "test.blocked.json.tmp")));
        Assert.Equal("keep", File.ReadAllText(sentinel));
    }

    [Fact]
    public void Temporary_file_collision_does_not_overwrite_the_live_cache_or_the_existing_file()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new ApkInspectionStore(_directory);
        var revision = Revision("test.installed");
        Assert.NotNull(store.Inspect(revision, NoTargets, false, () => true, token));
        var live = Path.Combine(_directory, "test.installed.json");
        var original = File.ReadAllBytes(live);
        var temporary = live + ".tmp";
        File.WriteAllText(temporary, "existing");

        Assert.NotNull(store.Inspect(revision with { Id = "v2", Updated = 3 }, NoTargets, false, () => true, token));

        Assert.Equal(original, File.ReadAllBytes(live));
        Assert.Equal("existing", File.ReadAllText(temporary));
        Assert.NotNull(new ApkInspectionStore(_directory).Find(revision));
    }

    [Fact]
    public void First_inspection_cleans_abandoned_files_and_keeps_new_cache()
    {
        var token = TestContext.Current.CancellationToken;
        var abandoned = Path.Combine(_directory, "test.old.json.tmp");
        File.WriteAllText(abandoned, "partial");
        var store = new ApkInspectionStore(_directory);
        var revision = Revision("test.new");

        Assert.NotNull(store.Inspect(revision, NoTargets, false, () => true, token));
        Assert.False(File.Exists(abandoned));
        Assert.False(File.Exists(Path.Combine(_directory, "test.new.json.tmp")));
        Assert.NotNull(new ApkInspectionStore(_directory).Find(revision));
    }

    [Fact]
    public async Task Prune_removes_only_confirmed_absent_entries_and_keeps_unknown_or_foreign_files()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new ApkInspectionStore(_directory);
        var removed = Revision("test.removed");
        var installed = Revision("test.installed");
        var unknown = Revision("test.unknown");
        foreach (var revision in new[] { removed, installed, unknown })
            Assert.NotNull(store.Inspect(revision, NoTargets, false, () => true, token));
        var foreign = Path.Combine(_directory, "foreign.json");
        File.WriteAllText(foreign, "{}");

        // Reopen to exercise persisted entries as well as the in-memory cache.
        var reopened = new ApkInspectionStore(_directory);
        Assert.NotNull(reopened.Find(installed));
        await reopened.QueuePrune(package => package switch
        {
            "test.removed" => false,
            "test.installed" => true,
            _ => null
        }).WaitAsync(TimeSpan.FromSeconds(5), token);

        Assert.Null(reopened.Find(removed));
        Assert.False(File.Exists(Path.Combine(_directory, "test.removed.json")));
        Assert.NotNull(reopened.Find(installed));
        Assert.NotNull(reopened.Find(unknown));
        Assert.True(File.Exists(foreign));
        Assert.True(File.Exists(Path.Combine(_directory, "test.installed.json")));
        Assert.True(File.Exists(Path.Combine(_directory, "test.unknown.json")));
    }

    [Fact]
    public async Task Confirmed_removal_during_throttle_clears_only_the_removed_package()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new ApkInspectionStore(_directory);
        var existing = Revision("test.kept");
        var removed = Revision("test.removed");
        Assert.NotNull(store.Inspect(existing, NoTargets, false, () => true, token));
        Assert.NotNull(store.Inspect(removed, NoTargets, false, () => true, token));
        await store.QueuePrune(_ => true).WaitAsync(TimeSpan.FromSeconds(5), token);
        var current = new HashSet<string> { existing.Package };
        await store.QueuePrune(package => current.Contains(package), current).WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Null(store.Find(removed));
        Assert.NotNull(store.Find(existing));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task Prune_is_throttled_and_cancellation_preserves_pending_entries()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new ApkInspectionStore(_directory);
        var revision = Revision("test.package");
        Assert.NotNull(store.Inspect(revision, NoTargets, false, () => true, token));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var work = store.QueuePrune(_ =>
        {
            entered.SetResult();
            release.Wait(token);
            return false;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        store.CancelPending();
        release.Set();
        await work.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.NotNull(store.Find(revision));

        await store.QueuePrune(_ => true).WaitAsync(TimeSpan.FromSeconds(5), token);
        var called = false;
        await store.QueuePrune(_ => { called = true; return false; });
        Assert.False(called);
        Assert.NotNull(store.Find(revision));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
