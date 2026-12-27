using Agnosia.Android.Files;
using Agnosia.Unit.TestSupport;
using Xunit;

namespace Agnosia.Unit.Android.Files;

public sealed class AgnosiaFileShuttleListingStoreTests
{
    [Fact]
    public void Paging_FailedFirstPagesDoNotReserveSnapshotSlots()
    {
        var store = new AgnosiaFileShuttleListingStore();
        var documents = new[] { Document("a"), Document("b") };
        for (var index = 0; index < 4; index++)
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                store.ReadPage("folder", null, 0, 0, 4096, () => documents));

        var pages = Enumerable.Range(0, 4)
            .Select(_ => store.ReadPage("folder", null, 0, 1, 4096, () => documents))
            .ToArray();
        Assert.All(pages, page => Assert.True(page.HasMore));
        Assert.Throws<InvalidOperationException>(() =>
            store.ReadPage("folder", null, 0, 1, 4096, () => documents));
        var last = store.ReadPage("folder", pages[0].PageToken, 1, 1, 4096, () => documents);
        Assert.False(last.HasMore);
        Assert.Contains("\"b\"", last.Json);
    }

    [Fact]
    public void Paging_SinglePageQueriesDoNotRequireFreeSnapshotSlots()
    {
        var store = new AgnosiaFileShuttleListingStore();
        var documents = new[] { Document("a"), Document("b") };
        var pages = Enumerable.Range(0, 4)
            .Select(_ => store.ReadPage("folder", null, 0, 1, 4096, () => documents))
            .ToArray();

        var empty = store.ReadPage("empty", null, 0, 1, 4096, () => []);
        var single = store.ReadPage("single", null, 0, 1, 4096, () => [Document("c")]);
        Assert.False(empty.HasMore);
        Assert.False(single.HasMore);
        Assert.False(string.IsNullOrEmpty(empty.PageToken));
        Assert.False(string.IsNullOrEmpty(single.PageToken));
        Assert.Throws<InvalidOperationException>(() =>
            store.ReadPage("folder", null, 0, 1, 4096, () => documents));
        foreach (var page in pages)
            Assert.False(store.ReadPage("folder", page.PageToken, 1, 1, 4096, () => documents).HasMore);
    }

    [Fact]
    public void Paging_RefreshesOnlyTheReadSnapshotAndReclaimsExpiredSlots()
    {
        var clock = new ManualClock();
        var store = new AgnosiaFileShuttleListingStore(clock);
        var documents = new[] { Document("a"), Document("b"), Document("c") };
        var pages = Enumerable.Range(0, 4)
            .Select(_ => store.ReadPage("folder", null, 0, 1, 4096, () => documents))
            .ToArray();

        clock.Advance(TimeSpan.FromMinutes(1));
        store.ReadPage("folder", pages[0].PageToken, 1, 1, 4096, () => documents);
        clock.Advance(TimeSpan.FromMinutes(1));

        foreach (var expired in pages.Skip(1))
            Assert.Throws<InvalidOperationException>(() =>
                store.ReadPage("folder", expired.PageToken, 1, 1, 4096, () => documents));
        var last = store.ReadPage("folder", pages[0].PageToken, 2, 1, 4096, () => documents);
        Assert.False(last.HasMore);
        Assert.True(store.ReadPage("folder", null, 0, 1, 4096, () => documents).HasMore);
    }

    [Fact]
    public void Paging_UsesOriginalSnapshotWhenDirectoryChanges()
    {
        var store = new AgnosiaFileShuttleListingStore();
        var original = new[] { Document("a"), Document("b") };
        var first = store.ReadPage("folder", null, 0, 1, 4096, () => original);
        var second = store.ReadPage("folder", first.PageToken, 1, 1, 4096,
            () => throw new InvalidOperationException("Directory must only be enumerated once."));
        Assert.Contains("\"b\"", second.Json);
        Assert.False(second.HasMore);
    }

    [Fact]
    public void Paging_RejectsTokenUsedForDifferentDirectory()
    {
        var store = new AgnosiaFileShuttleListingStore();
        var first = store.ReadPage("a", null, 0, 1, 4096, () => [Document("1"), Document("2")]);
        Assert.Throws<InvalidOperationException>(() => store.ReadPage("b", first.PageToken, 1, 1, 4096,
            () => [Document("3")]));
    }

    private static AgnosiaFileShuttleDocumentInfo Document(string name) => new(name, name, "text/plain", 0, 0, 0);
}
