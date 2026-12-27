using System.Collections.Concurrent;
using System.Text.Json;
using Agnosia.Android.Permissions.Apk;
using Agnosia.Models;

namespace Agnosia.Android.Permissions;

// One instance per Android process/profile. Inventory reads never wait for the scanner.
internal sealed class ApkInspectionStore(string? directory, IReadOnlySet<string>? stableTargets = null)
{
    private readonly ConcurrentDictionary<string, ApkInspection> _current = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _worker = new(1, 1);
    private readonly object _queueLock = new();
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, Func<bool>> _queued = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private bool _running;
    private bool _pruning;
    private bool _temporaryFilesChecked;
    private long? _lastPrune;
    private CancellationTokenSource _lifetime = new();
    private const int MaxQueued = 512;
    private const int MaxCacheBytes = 64 * 1024;

    public void CancelPending()
    {
        CancellationTokenSource old;
        lock (_queueLock)
        {
            _queued.Clear();
            _order.Clear();
            _lastPrune = null;
            old = _lifetime;
            _lifetime = new();
        }
        old.Cancel();
        old.Dispose();
    }

    // Call only with a profile-local check that returns false for a *confirmed*
    // absence, and null when visibility or profile state is uncertain.
    public Task QueuePrune(Func<string, bool?> isInstalled, IReadOnlySet<string>? current = null)
    {
        ArgumentNullException.ThrowIfNull(isInstalled);
        CancellationTokenSource lifetime;
        lock (_queueLock)
        {
            var now = Environment.TickCount64;
            if (_pruning || _lastPrune is { } last && now - last < TimeSpan.FromHours(6).TotalMilliseconds &&
                (current is null || !_current.Keys.Any(package => !current.Contains(package))))
                return Task.CompletedTask;
            _pruning = true;
            _lastPrune = now;
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        }
        return Task.Run(async () =>
        {
            using (lifetime)
            {
                try { await PruneAsync(isInstalled, lifetime.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (Exception e) when (e is not OutOfMemoryException) { }
                finally { lock (_queueLock) _pruning = false; }
            }
        });
    }

    private async Task PruneAsync(Func<string, bool?> isInstalled, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await _worker.WaitAsync(token).ConfigureAwait(false);
        try { CleanTemporaryFiles(token); }
        finally { _worker.Release(); }
        var packages = new HashSet<string>(_current.Keys, StringComparer.Ordinal);
        if (directory is not null && Directory.Exists(directory))
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly))
            {
                token.ThrowIfCancellationRequested();
                var package = Path.GetFileNameWithoutExtension(path);
                if (CachePath(package) is { } expected &&
                    string.Equals(path, expected, StringComparison.Ordinal)) packages.Add(package);
            }
        }

        foreach (var package in packages)
        {
            token.ThrowIfCancellationRequested();
            await _worker.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                // Recheck while holding the same worker used by Inspect, so a
                // concurrent scan cannot persist a record after its deletion.
                if (isInstalled(package) == false)
                {
                    token.ThrowIfCancellationRequested();
                    lock (_cacheLock)
                    {
                        if (CachePath(package) is { } path && ReadStored(path, allowOlder: true) is not null)
                            File.Delete(path);
                        _current.TryRemove(package, out _);
                    }
                }
            }
            catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
            {
                // Leave this entry for a later pass if it cannot be removed.
            }
            finally { _worker.Release(); }
            await Task.Delay(10, token).ConfigureAwait(false);
        }
    }

    public ApkInspection? Find(ApkRevision revision)
    {
        var result = GetPrevious(revision.Package);
        return result?.Id == revision.Id ? result : null;
    }

    // Return true from a slice to put its continuation behind all other pending packages.
    public bool TryQueueInspection(string package, Func<bool> process)
    {
        lock (_queueLock)
        {
            if (_queued.Count >= MaxQueued && !_queued.ContainsKey(package)) return false;
            if (!_queued.ContainsKey(package)) _order.Enqueue(package);
            _queued[package] = process;
            if (_running) return true;
            _running = true;
        }
        _ = Task.Run(DrainAsync);
        return true;
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            Func<bool> next;
            string package;
            CancellationTokenSource generation;
            lock (_queueLock)
            {
                if (_queued.Count == 0)
                {
                    _running = false;
                    return;
                }
                generation = _lifetime;
                package = _order.Dequeue();
                next = _queued[package];
                _queued.Remove(package);
            }
            try
            {
                if (next())
                {
                    lock (_queueLock)
                    {
                        if (_lifetime == generation && !_queued.ContainsKey(package))
                            TryQueueInspection(package, next);
                    }
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException) { /* A disappearing package cannot stall the queue. */ }
            await Task.Delay(35).ConfigureAwait(false);
        }
    }

    public ApkInspection? Inspect(ApkRevision revision, IReadOnlySet<string> vpnPackages,
        bool analyzeCode, Func<bool> stillCurrent, CancellationToken token)
    {
        using var lifetime = LinkLifetime(token);
        token = lifetime.Token;
        _worker.Wait(token);
        try
        {
            CleanTemporaryFiles(token);
            var previous = GetPrevious(revision.Package);
            if (!stillCurrent()) return null;
            var targetSetId = ApkInspection.IdentifyTargets(vpnPackages);
            if (previous?.Id == revision.Id)
            {
                // A queued manifest must never refresh the retry clock of a deeper inspection.
                var hasCode = previous.Evidence.CodeState != ApkCheckState.NotChecked;
                if (!analyzeCode && (hasCode || !previous.ShouldRetry)) return previous;
                if (analyzeCode && hasCode && previous.Evidence.Resume is null &&
                    !previous.ShouldRetry && previous.TargetSetId == targetSetId)
                    return previous;
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(analyzeCode ? TimeSpan.FromSeconds(12) : TimeSpan.FromSeconds(2));
            var resume = previous?.Id == revision.Id && previous.TargetSetId == targetSetId
                ? previous.Evidence : null;
            var evidence = ApkPrivacyScanner.Scan(revision.Paths, vpnPackages, analyzeCode, deadline.Token,
                token, revision.Package, resume);
            token.ThrowIfCancellationRequested();
            if (!stillCurrent()) return null;
            var result = ApkInspection.Create(revision, evidence, previous, targetSetId, stableTargets);
            _current[revision.Package] = result;
            Persist(revision.Package, result);
            return result;
        }
        finally { _worker.Release(); }
    }

    private CancellationTokenSource LinkLifetime(CancellationToken token)
    {
        lock (_queueLock) return CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, token);
    }

    private string? CachePath(string package)
    {
        if (directory is null || package.Length is 0 or > 240 ||
            package.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_'))) return null;
        return Path.Combine(directory, package + ".json");
    }

    private ApkInspection? GetPrevious(string package)
    {
        lock (_cacheLock) return GetPreviousLocked(package);
    }

    private ApkInspection? GetPreviousLocked(string package)
    {
        if (_current.TryGetValue(package, out var result)) return result;
        if (CachePath(package) is not { } path) return null;
        var stored = ReadStored(path);
        return stored is null ? null : _current.GetOrAdd(package, stored);
    }

    private static ApkInspection? ReadStored(string path, bool allowOlder = false)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > MaxCacheBytes) return null;
            using var stream = file.OpenRead();
            var stored = JsonSerializer.Deserialize(stream, ApkInspectionJson.Default.ApkInspection);
            if (stored is not { Evidence.VpnTargets: not null,
                Evidence.CodeVpnTargets: not null,
                Permissions: not null, Changes: not null, AddedPermissions: not null,
                RemovedPermissions: not null }) return null;
            if (stored.Schema != ApkInspection.CurrentSchema &&
                !(allowOlder && stored.Schema is > 0 and < ApkInspection.CurrentSchema)) return null;
            return stored;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private void Persist(string package, ApkInspection result)
    {
        if (CachePath(package) is not { } path) return;
        var temporary = path + ".tmp";
        var created = false;
        try
        {
            Directory.CreateDirectory(directory!);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(result, ApkInspectionJson.Default.ApkInspection);
            if (bytes.Length > MaxCacheBytes) return;
            // CreateNew avoids overwriting a file we did not create. The old
            // cache remains intact until the complete replacement is moved.
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(bytes);
            }
            File.Move(temporary, path, overwrite: true);
            created = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Memory cache still works. */ }
        finally
        {
            if (created)
                try { File.Delete(temporary); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _temporaryFilesChecked = false; }
        }
    }

    // Called while holding _worker, so an active write cannot be removed.
    private void CleanTemporaryFiles(CancellationToken token)
    {
        if (_temporaryFilesChecked) return;
        var complete = true;
        try
        {
            if (directory is not null && Directory.Exists(directory))
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*.json.tmp", SearchOption.TopDirectoryOnly))
                {
                    token.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(file);
                    if (!name.EndsWith(".json.tmp", StringComparison.Ordinal)) continue;
                    var package = name[..^9];
                    // Only package-shaped names in the dedicated cache directory
                    // belong to this store. Leave unrelated files and links alone.
                    if (!IsPackageName(package) || CachePath(package) is not { } path ||
                        !string.Equals(file, path + ".tmp", StringComparison.Ordinal) ||
                        (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                    try { File.Delete(file); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { complete = false; }
                }
            }
            _temporaryFilesChecked = complete;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsPackageName(string package)
    {
        if (package.Length is 0 or > 240 || !package.Contains('.')) return false;
        return package.Split('.').All(part => part.Length > 0 && char.IsAsciiLetter(part[0]) &&
            part.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'));
    }
}
