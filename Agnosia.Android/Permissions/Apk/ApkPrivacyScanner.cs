using Agnosia.Models;

namespace Agnosia.Android.Permissions.Apk;

// The cursor is valid only for the exact ordered set of APK paths, version and VPN targets.
internal sealed record ApkScanCursor(int Part, int Entry, int CompletedSlices, bool Recount = false,
    bool RetryDex = false, bool SkippedDex = false)
{
    public static ApkScanCursor AfterDexTimeout(ApkScanCursor? previous, int part, int entry, int slice, bool recount)
    {
        var stalled = previous is { RetryDex: true } && previous.Part == part && previous.Entry == entry;
        return new(part, stalled ? entry + 1 : entry, slice, recount, !stalled,
            stalled || previous?.SkippedDex == true);
    }
}

internal sealed record ApkEvidence
{
    public ApkCheckState ManifestState { get; init; }
    public ApkCheckState CodeState { get; init; }
    public string[] VpnTargets { get; init; } = [];
    public string[] CodeVpnTargets { get; init; } = [];
    public bool QueriesVpnServices { get; init; }
    public bool HasMapIntent { get; init; }
    public bool HasCalculatorIntent { get; init; }
    public DexSignals Code { get; init; }
    public ApkCodeCoverage? Coverage { get; init; }
    public ApkScanCursor? Resume { get; init; }
    public bool TransientFailure { get; init; }
}

internal static class ApkPrivacyScanner
{
    private const int MaxParts = 64;
    private const int MaxSlices = 5;
    private const int MaxFilesPerSlice = 32;
    private const int MaxBytesPerSlice = 64 * 1024 * 1024;
    private const int MaxNativeBytes = 32 * 1024 * 1024;
    private const int MaxLibraries = 256;

    public static ApkEvidence Scan(IReadOnlyList<string> paths, IReadOnlySet<string> knownVpns,
        bool analyzeCode, CancellationToken token, CancellationToken? caller = null, string? ownPackage = null,
        ApkEvidence? previous = null)
    {
        caller?.ThrowIfCancellationRequested();
        var cursor = analyzeCode ? previous?.Resume : null;
        if (cursor is not null && (cursor.Part < 0 || cursor.Part >= Math.Min(paths.Count, MaxParts) ||
            cursor.Entry < 0 || cursor.CompletedSlices is < 1 or >= MaxSlices || previous?.Coverage is null))
            cursor = null;
        // A deadline may interrupt discovery of later splits. Recount metadata on that rare path,
        // without scanning any already completed DEX again.
        var inventory = cursor is null || cursor.Recount;
        var saved = cursor is null ? null : previous;
        var vpnTargets = new HashSet<string>(saved?.VpnTargets ?? [], StringComparer.Ordinal);
        var codeTargets = new HashSet<string>(saved?.CodeVpnTargets ?? [], StringComparer.Ordinal);
        var vpnServices = saved?.QueriesVpnServices ?? false;
        var maps = saved?.HasMapIntent ?? false;
        var calculator = saved?.HasCalculatorIntent ?? false;
        var code = saved?.Code ?? DexSignals.None;
        var transient = saved?.TransientFailure ?? false;
        var manifest = new ManifestCoverage();
        var coverage = saved?.Coverage ?? new ApkCodeCoverage();
        var gaps = cursor?.SkippedDex == true ? coverage.Gaps : coverage.Gaps & ~ApkCoverageGap.Timeout;
        if (paths.Count == 0)
        {
            // Android may report a package before its source path becomes available.
            gaps |= ApkCoverageGap.ReadError;
            transient = true;
        }
        var files = inventory ? 0 : coverage.DexFiles;
        var read = coverage.DexRead;
        var partial = coverage.DexPartial;
        var native = new NativeCoverage(inventory ? new() : coverage);
        var slice = (cursor?.CompletedSlices ?? 0) + 1;
        var budget = MaxBytesPerSlice;
        var remainingFiles = MaxFilesPerSlice;
        ApkScanCursor? next = null;
        using var buffer = new DexScanBuffer();

        for (var part = inventory ? 0 : cursor!.Part; part < paths.Count; part++)
        {
            if (part >= MaxParts)
            {
                manifest.Limited = true;
                gaps |= ApkCoverageGap.ArchiveLimit;
                break;
            }
            var manifestDone = !inventory;
            var index = part == cursor?.Part ? cursor.Entry : 0;
            var readingDex = false;
            try
            {
                token.ThrowIfCancellationRequested();
                using var input = new FileStream(paths[part], FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, 64 * 1024);
                using var archive = new ApkArchive(input, token);
                var entries = archive.Entries;
                if (inventory)
                {
                    try
                    {
                        var entry = entries.FirstOrDefault(e => e.FullName == "AndroidManifest.xml");
                        if (entry is null) manifest.Failed = true;
                        else if (entry.Length > ApkManifestReader.MaxBytes) manifest.Limited = true;
                        else
                        {
                            var bytes = new byte[(int)entry.Length];
                            ReadEntry(entry, bytes, token);
                            var result = ApkManifestReader.Read(bytes, token);
                            foreach (var package in result.Packages)
                                if (package != ownPackage && knownVpns.Contains(package)) vpnTargets.Add(package);
                            vpnServices |= result.QueriesVpnServices;
                            maps |= result.HasMapIntent;
                            calculator |= result.HasCalculatorIntent;
                            manifest.Any = true;
                        }
                    }
                    catch (Exception e) when (IsReadFailure(e))
                    {
                        manifest.Failed = true;
                        transient |= IsTransient(e);
                    }
                    manifestDone = true;
                }

                if (!analyzeCode) continue;
                // Inventory all splits once, including entries beyond this slice. On subsequent passes
                // start at the deferred entry. A missing split cannot shift an ordinal into a different APK.
                if (inventory)
                {
                    foreach (var file in entries)
                    {
                        token.ThrowIfCancellationRequested();
                        if (file.FullName.EndsWith(".so", StringComparison.Ordinal)) native.Inspect(file, token);
                        else if (file.FullName.EndsWith(".dex", StringComparison.Ordinal)) files++;
                    }
                }
                if (part < cursor?.Part || next is not null) continue;
                if (index > entries.Count) throw new InvalidDataException();
                for (; index < entries.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var file = entries[index];
                    if (!file.FullName.EndsWith(".dex", StringComparison.Ordinal)) continue;
                    if (file.IsEncrypted)
                    {
                        code |= DexSignals.Protected;
                        gaps |= ApkCoverageGap.Encrypted;
                        continue;
                    }
                    if (!file.FullName.StartsWith("classes", StringComparison.Ordinal) || file.FullName.Contains('/'))
                    {
                        gaps |= ApkCoverageGap.UnsupportedDex;
                        continue;
                    }
                    if (file.Length > DexPrivacyReader.MaxDexBytes)
                    {
                        gaps |= ApkCoverageGap.CodeLimit;
                        continue;
                    }
                    if (remainingFiles == 0 || file.Length > budget)
                    {
                        if (slice < MaxSlices)
                        {
                            next = new(part, index, slice, SkippedDex: cursor?.SkippedDex == true);
                            break;
                        }
                        gaps |= ApkCoverageGap.CodeLimit;
                        continue;
                    }
                    remainingFiles--;
                    budget -= (int)file.Length;
                    readingDex = true;
                    try
                    {
                        var bytes = buffer.Get((int)file.Length);
                        ReadEntry(file, bytes, token);
                        var signals = DexPrivacyReader.Read(bytes, (int)file.Length, knownVpns, token,
                            out var inspected, ownPackage, caller, codeTargets);
                        // A budget expiration is retried at this entry. Preserve its evidence but
                        // do not turn an interrupted parse into a permanent format error.
                        code |= token.IsCancellationRequested
                            ? signals & ~(DexSignals.Partial | DexSignals.IncompleteDex) : signals;
                        token.ThrowIfCancellationRequested();
                        if (signals.HasFlag(DexSignals.UnresolvedDynamicCall)) gaps |= ApkCoverageGap.DynamicCall;
                        if (signals.HasFlag(DexSignals.UnsupportedDex)) gaps |= ApkCoverageGap.UnsupportedDex;
                        if (signals.HasFlag(DexSignals.IncompleteDex)) gaps |= ApkCoverageGap.IncompleteDex;
                        if (inspected)
                        {
                            if (signals.HasFlag(DexSignals.Partial)) partial++;
                            read++;
                        }
                    }
                    catch (Exception e) when (IsReadFailure(e))
                    {
                        gaps |= ApkCoverageGap.ReadError;
                        transient |= IsTransient(e);
                    }
                    readingDex = false;
                }
                if (!inventory && next is not null) break;
            }
            catch (OperationCanceledException) when (caller is { IsCancellationRequested: false } && token.IsCancellationRequested)
            {
                manifest.Limited |= !manifestDone || part + 1 < paths.Count;
                gaps |= ApkCoverageGap.Timeout;
                if (readingDex && slice < MaxSlices)
                    next = ApkScanCursor.AfterDexTimeout(cursor, part, index, slice, inventory);
                else if (analyzeCode && slice < MaxSlices &&
                    (next is not null || read > coverage.DexRead || cursor is not null && !coverage.Gaps.HasFlag(ApkCoverageGap.Timeout)))
                {
                    var retry = next ?? new ApkScanCursor(part, index, slice, SkippedDex: cursor?.SkippedDex == true);
                    next = retry with { Recount = inventory };
                }
                else
                {
                    // Do not keep re-running a file that exhausted the deadline twice.
                    transient |= cursor is null;
                }
                break;
            }
            catch (ApkArchiveLimitException)
            {
                manifest.Limited = true;
                gaps |= ApkCoverageGap.ArchiveLimit;
            }
            catch (Exception e) when (IsReadFailure(e))
            {
                manifest.Failed = true;
                gaps |= ApkCoverageGap.ReadError;
                transient |= IsTransient(e);
            }
        }

        caller?.ThrowIfCancellationRequested();
        coverage = native.Apply(coverage) with
        {
            DexFiles = files, DexRead = read, DexPartial = partial, HasMore = next is not null,
            CompletedSlices = slice, Gaps = gaps
        };
        return new ApkEvidence
        {
            ManifestState = inventory ? manifest.State : saved!.ManifestState,
            CodeState = analyzeCode ? GetState(coverage) : ApkCheckState.NotChecked,
            VpnTargets = vpnTargets.Order(StringComparer.Ordinal).ToArray(),
            CodeVpnTargets = codeTargets.Order(StringComparer.Ordinal).ToArray(),
            QueriesVpnServices = vpnServices,
            HasMapIntent = maps,
            HasCalculatorIntent = calculator,
            Code = code,
            Coverage = analyzeCode ? coverage : null,
            Resume = next,
            TransientFailure = transient
        };
    }

    private static ApkCheckState GetState(ApkCodeCoverage coverage)
    {
        if (coverage.HasMore) return ApkCheckState.Partial;
        if (coverage.Gaps.HasFlag(ApkCoverageGap.Encrypted)) return ApkCheckState.Protected;
        if ((coverage.Gaps & (ApkCoverageGap.Timeout | ApkCoverageGap.ArchiveLimit | ApkCoverageGap.CodeLimit)) != 0)
            return ApkCheckState.LimitReached;
        if (coverage.DexRead == 0) return ApkCheckState.Unavailable;
        return coverage.Gaps == ApkCoverageGap.None && coverage.DexRead == coverage.DexFiles && coverage.DexPartial == 0
            ? ApkCheckState.Checked : ApkCheckState.Partial;
    }

    private static void ReadEntry(ApkEntry entry, byte[] bytes, CancellationToken token)
    {
        using var source = entry.Open();
        for (var offset = 0; offset < entry.Length;)
        {
            token.ThrowIfCancellationRequested();
            int count = source.Read(bytes, offset, Math.Min(64 * 1024, (int)entry.Length - offset));
            if (count == 0) throw new InvalidDataException();
            offset += count;
        }
        if (source.ReadByte() != -1) throw new InvalidDataException();
    }

    private static bool IsTransient(Exception error) => error is IOException or UnauthorizedAccessException;

    private static bool IsReadFailure(Exception error) =>
        error is not (OperationCanceledException or OutOfMemoryException or StackOverflowException);

    private struct ManifestCoverage
    {
        public bool Any;
        public bool Limited;
        public bool Failed;

        public readonly ApkCheckState State => Limited ? ApkCheckState.LimitReached :
            !Any ? ApkCheckState.Unavailable : Failed ? ApkCheckState.Partial : ApkCheckState.Checked;
    }

    private sealed class NativeCoverage(ApkCodeCoverage previous)
    {
        private int _budget = MaxNativeBytes;
        private int _files = previous.NativeFiles;
        private int _inspected = previous.NativeInspected;
        private int _partial = previous.NativePartial;
        private NativeSignals _signals;

        public void Inspect(ApkEntry file, CancellationToken token)
        {
            if (++_files > MaxLibraries || _budget <= 0 || file.IsEncrypted) return;
            try
            {
                using var source = file.Open();
                var result = ElfPrivacyReader.Read(source, file.Length, token, _budget);
                _budget -= result.BytesRead;
                if (!result.Inspected) return;
                _inspected++;
                if (!result.Complete) _partial++;
                _signals |= result.Signals;
            }
            catch (Exception e) when (IsReadFailure(e))
            {
                // A bad local ZIP header must not prevent inspecting the next library.
                // ElfPrivacyReader accounts for every byte consumed after a successful open.
            }
        }

        public ApkCodeCoverage Apply(ApkCodeCoverage coverage) => coverage with
        {
            NativeFiles = _files, NativeInspected = _inspected, NativePartial = _partial,
            HasJavaBindings = coverage.HasJavaBindings || _signals.HasFlag(NativeSignals.Jni),
            ImportsLibraryLoader = coverage.ImportsLibraryLoader || _signals.HasFlag(NativeSignals.LibraryLoading),
            ImportsProcessExecution = coverage.ImportsProcessExecution || _signals.HasFlag(NativeSignals.ProcessExecution)
        };
    }
}
