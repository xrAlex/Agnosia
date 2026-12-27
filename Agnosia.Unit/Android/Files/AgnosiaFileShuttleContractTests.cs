using Agnosia.Android.Files;
using Xunit;

namespace Agnosia.Unit.Android.Files;

public sealed class AgnosiaFileShuttleContractTests
{
    [Fact]
    public void Mutation_deadline_includes_queue_time_and_does_not_restart_between_children()
    {
        var sent = FileShuttleMutationDeadline.FromTimeout(50_000, TimeSpan.FromSeconds(2));
        var received = new FileShuttleMutationDeadline(sent.ElapsedMilliseconds);

        received.ThrowIfExpired(51_900);
        received.ThrowIfExpired(51_999);
        Assert.Throws<TimeoutException>(() => received.ThrowIfExpired(52_000));
        Assert.Throws<TimeoutException>(() => received.ThrowIfExpired(53_500));
    }

    [Fact]
    public void Missing_deadline_cannot_authorize_a_file_change()
    {
        var missing = default(FileShuttleMutationDeadline);

        Assert.Throws<TimeoutException>(() => missing.ThrowIfExpired(0));
        Assert.Throws<TimeoutException>(() => missing.ThrowIfExpired(50_000));
    }

    [Fact]
    public void Deletion_notifies_the_same_parent_document_that_the_directory_cursor_observes()
    {
        const string root = "/storage/emulated/10";
        const string nested = root + "/Download";

        Assert.Equal(AgnosiaFileShuttleContract.DummyRoot, AgnosiaFileShuttleContract.DocumentId(root, root));
        Assert.Equal(nested, AgnosiaFileShuttleContract.DocumentId(nested, root));
    }

    [Theory]
    [InlineData("/storage/emulated/10", "/storage/emulated/10", true)]
    [InlineData("/storage/emulated/10/Download/file.txt", "/storage/emulated/10", true)]
    [InlineData("/storage/emulated/10/Download", "/storage/emulated/10/", true)]
    [InlineData("/storage/emulated/100/Download", "/storage/emulated/10", false)]
    [InlineData("/storage/emulated/0/Download", "/storage/emulated/10", false)]
    [InlineData("/storage/emulated/10-backup", "/storage/emulated/10", false)]
    public void Canonical_paths_must_be_inside_the_storage_root(
        string canonicalPath, string storageRoot, bool expected)
    {
        Assert.Equal(expected, AgnosiaFileShuttleContract.IsWithinStorage(canonicalPath, storageRoot));
    }
}
