using Agnosia.Android.Commands.Handlers;
using Xunit;

namespace Agnosia.Unit.Android.Commands;

public sealed class QueryWidgetAppsTests
{
    [Fact]
    public void Empty_inventory_releases_the_token()
    {
        var cache = new WidgetSnapshotCache(TimeProvider.System);
        var revision = Assert.IsType<string>(cache.Begin("token"));
        var page = Assert.IsType<QueryWidgetAppsResponse>(cache.Publish("token", revision, []));

        Assert.Empty(page.Apps);
        Assert.False(page.HasMore);
        Assert.Equal(0, page.NextOffset);
        Assert.Null(cache.Next("token", revision, 0));
        Assert.NotNull(cache.Begin("token"));
    }

    [Fact]
    public void Pages_use_one_immutable_snapshot_and_require_sequential_offsets()
    {
        var cache = new WidgetSnapshotCache(TimeProvider.System);
        var apps = Enumerable.Range(0, QueryWidgetAppsCommandHandler.PageSize * 2 + 1)
            .Select(i => App($"package.{i:D3}")).ToArray();
        var revision = Assert.IsType<string>(cache.Begin("token"));
        var first = Assert.IsType<QueryWidgetAppsResponse>(cache.Publish("token", revision, apps));
        Assert.True(first.HasMore);
        Assert.Equal(QueryWidgetAppsCommandHandler.PageSize, first.NextOffset);
        var original = apps[first.NextOffset];
        apps[first.NextOffset] = original with { Hidden = true };

        Assert.Null(cache.Next("token", revision, first.NextOffset + 1));
        Assert.Null(cache.Next("token", "wrong", first.NextOffset));
        Assert.Null(cache.Next("other", revision, first.NextOffset));
        var second = Assert.IsType<QueryWidgetAppsResponse>(cache.Next("token", revision, first.NextOffset));
        Assert.Equal(original, second.Apps[0]);
        Assert.Null(cache.Next("token", revision, first.NextOffset));
        var last = Assert.IsType<QueryWidgetAppsResponse>(cache.Next("token", revision, second.NextOffset));
        Assert.False(last.HasMore);
        Assert.Single(last.Apps);
        Assert.Null(cache.Next("token", revision, second.NextOffset));
    }

    [Fact]
    public void Old_revision_cannot_read_a_new_snapshot_for_the_same_token()
    {
        var cache = new WidgetSnapshotCache(TimeProvider.System);
        var apps = Enumerable.Range(0, QueryWidgetAppsCommandHandler.PageSize + 1)
            .Select(i => App(i.ToString())).ToArray();
        var oldRevision = Assert.IsType<string>(cache.Begin("token"));
        var first = Assert.IsType<QueryWidgetAppsResponse>(cache.Publish("token", oldRevision, apps));
        Assert.NotNull(cache.Next("token", oldRevision, first.NextOffset));
        var newRevision = Assert.IsType<string>(cache.Begin("token"));
        Assert.NotEqual(oldRevision, newRevision);
        Assert.NotNull(cache.Publish("token", newRevision, apps));
        Assert.Null(cache.Next("token", oldRevision, first.NextOffset));
        cache.Cancel("token", oldRevision);
        Assert.NotNull(cache.Next("token", newRevision, first.NextOffset));
    }

    [Fact]
    public void Cache_bounds_capacity_lifetime_and_inventory_size()
    {
        var clock = new TestClock();
        var cache = new WidgetSnapshotCache(clock);
        var revision = Assert.IsType<string>(cache.Begin("first"));
        Assert.Null(cache.Begin("first"));
        for (var i = 1; i < WidgetSnapshotCache.Capacity; i++)
            Assert.NotNull(cache.Begin($"token{i}"));
        Assert.Null(cache.Begin("overflow"));
        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.Null(cache.Publish("first", revision, [App("a")]));
        var fresh = Assert.IsType<string>(cache.Begin("first"));
        var oversized = Enumerable.Range(0, QueryWidgetAppsCommandHandler.MaxApps + 1)
            .Select(i => App(i.ToString())).ToArray();
        Assert.Null(cache.Publish("first", fresh, oversized));
        Assert.NotNull(cache.Begin("first"));
    }

    [Fact]
    public void Concurrent_requests_cannot_consume_the_same_page_twice()
    {
        var cache = new WidgetSnapshotCache(TimeProvider.System);
        var revision = Assert.IsType<string>(cache.Begin("token"));
        var apps = Enumerable.Range(0, QueryWidgetAppsCommandHandler.PageSize * 2 + 1)
            .Select(i => App(i.ToString())).ToArray();
        var first = Assert.IsType<QueryWidgetAppsResponse>(cache.Publish("token", revision, apps));
        var successes = 0;
        Parallel.For(0, 16, _ =>
        {
            if (cache.Next("token", revision, first.NextOffset) is not null)
                Interlocked.Increment(ref successes);
        });
        Assert.Equal(1, successes);
    }

    private sealed class TestClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan elapsed) => _ticks += elapsed.Ticks;
    }

    private static WidgetPackageInfo App(string package) =>
        new(package, package, 1, false, false, false, false, null);
}
