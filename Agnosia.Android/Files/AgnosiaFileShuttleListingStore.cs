namespace Agnosia.Android.Files;

internal sealed class AgnosiaFileShuttleListingStore(TimeProvider clock)
{
    private const int MaxSnapshots = 4;
    private const long MaxSnapshotCharacters = 2_000_000;
    private readonly Dictionary<string, Snapshot> _snapshots = [];

    public AgnosiaFileShuttleListingStore() : this(TimeProvider.System) { }

    // The service's single Handler owns the store.
    public AgnosiaFileShuttlePayloadPage ReadPage(string path, string? token, int offset,
        int maxItems, int maxBytes, Func<IReadOnlyList<AgnosiaFileShuttleDocumentInfo>> load)
    {
        var now = clock.GetUtcNow();
        foreach (var (key, entry) in _snapshots)
            if (entry.ExpiresAt <= now) _snapshots.Remove(key);

        IReadOnlyList<AgnosiaFileShuttleDocumentInfo> documents;
        var firstPage = false;
        if (string.IsNullOrEmpty(token))
        {
            if (offset != 0) throw new InvalidOperationException("Directory snapshot token is missing.");
            documents = load();
            if (documents.Sum(item => (long)item.DocumentId.Length + item.DisplayName.Length + item.MimeType.Length + 64) > MaxSnapshotCharacters)
                throw new InvalidOperationException("Directory exceeds the File Shuttle snapshot size limit.");
            token = Guid.NewGuid().ToString("N");
            firstPage = true;
        }
        else
        {
            if (!_snapshots.TryGetValue(token, out var snapshot) || snapshot.Path != path)
                throw new InvalidOperationException("Directory snapshot expired or belongs to another directory.");
            documents = snapshot.Documents;
        }

        var page = AgnosiaFileShuttlePayloadPager.CreatePage(documents, offset, maxItems, maxBytes);
        if (!page.HasMore)
        {
            if (!firstPage) _snapshots.Remove(token);
        }
        else
        {
            if (firstPage && _snapshots.Count >= MaxSnapshots)
                throw new InvalidOperationException("Too many simultaneous directory queries.");
            _snapshots[token] = new Snapshot(path, documents, now.AddMinutes(2));
        }
        return page with { PageToken = token };
    }

    private sealed record Snapshot(string Path, IReadOnlyList<AgnosiaFileShuttleDocumentInfo> Documents, DateTimeOffset ExpiresAt);
}
