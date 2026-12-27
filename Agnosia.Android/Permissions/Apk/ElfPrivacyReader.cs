using System.Buffers;
using System.Buffers.Binary;

namespace Agnosia.Android.Permissions.Apk;

[Flags]
internal enum NativeSignals
{
    None = 0,
    Jni = 1,
    LibraryLoading = 2,
    ProcessExecution = 4,
    SymbolLookup = 8,
    Debugging = 16
}

internal readonly record struct ElfResult(bool Inspected, bool Complete, NativeSignals Signals, int BytesRead = 0);

// Reads dynamic symbols from an ELF file prefix. Does not load libraries or execute code.
internal static class ElfPrivacyReader
{
    internal const int MaxPrefixBytes = 2 * 1024 * 1024;
    private const int MaxProgramHeaders = 128;
    private const int MaxDynamicEntries = 4096;
    private const int MaxSymbols = 65536;
    private const int MaxNameBytes = 512;

    public static ElfResult Read(Stream source, long length, CancellationToken token) =>
        Read(source, length, token, MaxPrefixBytes);

    public static ElfResult Read(Stream source, long length, CancellationToken token, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(source);
        token.ThrowIfCancellationRequested();
        if (length < 0 || maxBytes <= 0 || !source.CanRead) return default;
        using var prefix = new Prefix(source, length, Math.Min(maxBytes, MaxPrefixBytes), token);
        var result = ReadCore(prefix, length, token);
        return result with { BytesRead = prefix.BytesRead };
    }

    private static ElfResult ReadCore(Prefix prefix, long length, CancellationToken token)
    {
        var inspected = false;
        var signals = NativeSignals.None;
        try
        {
            var ident = prefix.At(0, 16);
            if (!ident[..4].SequenceEqual("\u007fELF"u8) || ident[4] is not (1 or 2) ||
                ident[5] != 1 || ident[6] != 1) return default;
            var wide = ident[4] == 2;
            var header = prefix.At(0, wide ? 64 : 52);
            if (U16(header, 16) != 3 || U32(header, 20) != 1) return default;
            var phOffset = wide ? U64(header, 32) : U32(header, 28);
            var phSize = U16(header, wide ? 54 : 42);
            var phCount = U16(header, wide ? 56 : 44);
            if (phSize != (wide ? 56 : 32) || phCount is 0 or > MaxProgramHeaders)
                return new(true, false, signals);
            inspected = true;
            var headers = prefix.At(phOffset, checked(phSize * phCount));
            var segments = new List<Segment>(phCount);
            ulong dynamicOffset = 0, dynamicSize = 0;
            for (var i = 0; i < phCount; i++)
            {
                token.ThrowIfCancellationRequested();
                var ph = headers.Slice(i * phSize, phSize);
                var type = U32(ph, 0);
                if (type is not (1 or 2)) continue;
                ulong offset = wide ? U64(ph, 8) : U32(ph, 4);
                ulong address = wide ? U64(ph, 16) : U32(ph, 8);
                ulong size = wide ? U64(ph, 32) : U32(ph, 16);
                if (offset > (ulong)length || size > (ulong)length - offset)
                    return new(inspected, false, signals);
                if (type == 1) segments.Add(new(address, offset, size));
                else
                {
                    if (dynamicSize != 0) return new(inspected, false, signals);
                    dynamicOffset = offset;
                    dynamicSize = size;
                }
            }

            var entrySize = wide ? 16 : 8;
            if (dynamicSize == 0 || dynamicSize % (uint)entrySize != 0 ||
                dynamicSize / (uint)entrySize > MaxDynamicEntries) return new(inspected, false, signals);
            var dynamic = prefix.At(dynamicOffset, checked((int)dynamicSize));
            ulong sym = 0, str = 0, strSize = 0, symSize = 0, hash = 0, gnuHash = 0;
            var terminated = false;
            for (var pos = 0; pos < dynamic.Length; pos += entrySize)
            {
                token.ThrowIfCancellationRequested();
                ulong tag = wide ? U64(dynamic, pos) : U32(dynamic, pos);
                ulong value = wide ? U64(dynamic, pos + 8) : U32(dynamic, pos + 4);
                if (tag == 0) { terminated = true; break; }
                switch (tag)
                {
                    case 4: Set(ref hash, value); break;
                    case 5: Set(ref str, value); break;
                    case 6: Set(ref sym, value); break;
                    case 10: Set(ref strSize, value); break;
                    case 11: Set(ref symSize, value); break;
                    case 0x6ffffef5: Set(ref gnuHash, value); break;
                }
            }
            var symbolSize = wide ? 24 : 16;
            if (!terminated || sym == 0 || str == 0 || strSize == 0 || symSize != (uint)symbolSize)
                return new(inspected, false, signals);
            var count = hash != 0
                ? SysVCount(prefix, Map(segments, hash, 8))
                : gnuHash != 0 ? GnuCount(prefix, segments, gnuHash, wide, token) : 0;
            if (count is 0 or > MaxSymbols) return new(inspected, false, signals);
            var symOffset = Map(segments, sym, checked((ulong)count * (uint)symbolSize));
            var strOffset = Map(segments, str, strSize);
            // Bulk-read the symbol table for forward-only streams. Seekable
            // streams already read and cache pages as needed.
            prefix.PrefetchForward(symOffset, checked(count * symbolSize));
            var complete = true;
            for (var i = 0; i < count; i++)
            {
                if ((i & 127) == 0) token.ThrowIfCancellationRequested();
                var symbol = prefix.At(checked(symOffset + (ulong)i * (uint)symbolSize), symbolSize);
                var nameIndex = U32(symbol, 0);
                var info = symbol[wide ? 4 : 12];
                var visibility = symbol[wide ? 5 : 13] & 3;
                var section = U16(symbol, wide ? 6 : 14);
                if (nameIndex == 0 || (info >> 4) is not (1 or 2 or 10) ||
                    (info & 15) is not (0 or 2 or 10)) continue;
                if (nameIndex >= strSize) { complete = false; continue; }
                if (!TryName(prefix, checked(strOffset + nameIndex), strSize - nameIndex, out var name))
                {
                    complete = false;
                    continue;
                }
                if (section == 0)
                    signals |= Import(name);
                else if (visibility is 0 or 3 && (name.SequenceEqual("JNI_OnLoad"u8) ||
                         name.StartsWith("Java_"u8) || name.SequenceEqual("JNI_OnUnload"u8)))
                    signals |= NativeSignals.Jni;
            }
            return new(inspected, complete, signals);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or OverflowException)
        {
            return new(inspected, false, signals);
        }
    }

    private static NativeSignals Import(ReadOnlySpan<byte> name)
    {
        if (name.SequenceEqual("RegisterNatives"u8)) return NativeSignals.Jni;
        if (name.SequenceEqual("dlopen"u8) || name.SequenceEqual("android_dlopen_ext"u8))
            return NativeSignals.LibraryLoading;
        if (name.SequenceEqual("dlsym"u8) || name.SequenceEqual("dlvsym"u8))
            return NativeSignals.SymbolLookup;
        if (name.SequenceEqual("execve"u8) || name.SequenceEqual("execv"u8) ||
            name.SequenceEqual("execvp"u8) || name.SequenceEqual("execl"u8) ||
            name.SequenceEqual("execlp"u8) || name.SequenceEqual("execle"u8) ||
            name.SequenceEqual("posix_spawn"u8) || name.SequenceEqual("posix_spawnp"u8) ||
            name.SequenceEqual("system"u8) || name.SequenceEqual("popen"u8))
            return NativeSignals.ProcessExecution;
        if (name.SequenceEqual("ptrace"u8) || name.SequenceEqual("process_vm_readv"u8))
            return NativeSignals.Debugging;
        return NativeSignals.None;
    }

    private static bool TryName(Prefix prefix, ulong offset, ulong available, out ReadOnlySpan<byte> name)
    {
        var limit = (int)Math.Min((ulong)MaxNameBytes, available);
        for (var i = 0; i < limit; i += 64)
        {
            var chunk = prefix.At(checked(offset + (uint)i), Math.Min(64, limit - i));
            var end = chunk.IndexOf((byte)0);
            if (end >= 0)
            {
                name = prefix.At(offset, i + end);
                return true;
            }
        }
        name = default;
        return false;
    }

    private static int SysVCount(Prefix prefix, ulong offset)
    {
        var header = prefix.At(offset, 8);
        var buckets = U32(header, 0);
        var count = U32(header, 4);
        if (buckets is 0 or > MaxSymbols || count is 0 or > MaxSymbols)
            throw new InvalidDataException();
        return (int)count;
    }

    private static int GnuCount(Prefix prefix, List<Segment> segments, ulong address, bool wide,
        CancellationToken token)
    {
        var header = prefix.At(Map(segments, address, 16), 16);
        var buckets = U32(header, 0);
        var first = U32(header, 4);
        var bloom = U32(header, 8);
        if (buckets is 0 or > MaxSymbols || first > MaxSymbols || bloom is 0 or > MaxSymbols)
            throw new InvalidDataException();
        var bucketAddress = checked(address + 16 + (ulong)bloom * (wide ? 8UL : 4UL));
        var table = prefix.At(Map(segments, bucketAddress, (ulong)buckets * 4), checked((int)buckets * 4));
        uint max = 0;
        for (var i = 0; i < buckets; i++)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            var value = U32(table, checked((int)i * 4));
            if (value != 0 && (value < first || value >= MaxSymbols)) throw new InvalidDataException();
            if (value > max) max = value;
        }
        if (max == 0) return checked((int)first);
        var chainAddress = checked(bucketAddress + (ulong)buckets * 4 + (ulong)(max - first) * 4);
        for (var index = max; index < MaxSymbols; index++, chainAddress = checked(chainAddress + 4))
        {
            if ((index & 255) == 0) token.ThrowIfCancellationRequested();
            var chain = prefix.At(Map(segments, chainAddress, 4), 4);
            if ((U32(chain, 0) & 1) != 0) return checked((int)index + 1);
        }
        throw new InvalidDataException();
    }

    private static ulong Map(List<Segment> segments, ulong address, ulong size)
    {
        ulong? result = null;
        foreach (var segment in segments)
        {
            if (address < segment.Address) continue;
            var delta = address - segment.Address;
            if (delta > segment.Size || size > segment.Size - delta) continue;
            var offset = checked(segment.Offset + delta);
            if (result is { } existing && existing != offset) throw new InvalidDataException();
            result = offset;
        }
        return result ?? throw new InvalidDataException();
    }

    private static void Set(ref ulong target, ulong value)
    {
        if (target != 0 && target != value) throw new InvalidDataException();
        target = value;
    }

    private static ushort U16(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
    private static uint U32(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    private static ulong U64(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]);

    private readonly record struct Segment(ulong Address, ulong Offset, ulong Size);

    // Non-seekable entries are read as a bounded prefix. Seekable entries use
    // bounded, cached pages so distant ELF tables do not require reading the file.
    private sealed class Prefix : IDisposable
    {
        private const int PageSize = 16 * 1024;
        private readonly Stream _stream;
        private readonly long _length;
        private readonly int _budget;
        private readonly CancellationToken _token;
        private readonly long _origin;
        private readonly Dictionary<long, Page>? _pages;
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(4096);
        private byte[] _scratch = [];
        private int _read;

        public Prefix(Stream stream, long length, int budget, CancellationToken token)
        {
            _stream = stream;
            _length = length;
            _budget = budget;
            _token = token;
            if (stream.CanSeek)
            {
                _origin = stream.Position;
                _pages = new();
            }
        }

        public int BytesRead => _read;

        public void PrefetchForward(ulong offset, int count)
        {
            if (_pages == null) _ = At(offset, count);
        }

        // Returned spans are valid only until the next At call.
        public ReadOnlySpan<byte> At(ulong offset, int count)
        {
            if (count < 0 || offset > (ulong)_length || (ulong)count > (ulong)_length - offset)
                throw new InvalidDataException();
            if (count == 0) return ReadOnlySpan<byte>.Empty;
            if (_pages != null) return SeekAt((long)offset, count);
            if (offset > (ulong)_budget || (ulong)count > (ulong)_budget - offset) throw new InvalidDataException();
            var end = checked((int)offset + count);
            if (end > _buffer.Length)
            {
                var expanded = ArrayPool<byte>.Shared.Rent(Math.Min(MaxPrefixBytes,
                    Math.Max(end, Math.Min(MaxPrefixBytes, _buffer.Length * 2))));
                _buffer.AsSpan(0, _read).CopyTo(expanded);
                _buffer.AsSpan(0, _read).Clear();
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = expanded;
            }
            while (_read < end)
            {
                _token.ThrowIfCancellationRequested();
                var amount = _stream.Read(_buffer, _read, Math.Min(64 * 1024, end - _read));
                if (amount == 0) throw new EndOfStreamException();
                _read += amount;
            }
            return _buffer.AsSpan((int)offset, count);
        }

        private ReadOnlySpan<byte> SeekAt(long offset, int count)
        {
            var pageStart = offset / PageSize * PageSize;
            var inPage = (int)(offset - pageStart);
            var page = GetPage(pageStart);
            if (count <= page.Length - inPage)
                return page.Buffer.AsSpan(inPage, count);

            // Only cross-page requests need a contiguous temporary buffer.
            if (_scratch.Length < count)
            {
                if (_scratch.Length != 0)
                {
                    _scratch.AsSpan().Clear();
                    ArrayPool<byte>.Shared.Return(_scratch);
                }
                _scratch = ArrayPool<byte>.Shared.Rent(count);
            }
            var copied = 0;
            while (copied < count)
            {
                _token.ThrowIfCancellationRequested();
                var position = checked(offset + copied);
                pageStart = position / PageSize * PageSize;
                inPage = (int)(position - pageStart);
                page = GetPage(pageStart);
                var amount = Math.Min(count - copied, page.Length - inPage);
                if (amount <= 0) throw new InvalidDataException();
                page.Buffer.AsSpan(inPage, amount).CopyTo(_scratch.AsSpan(copied));
                copied += amount;
            }
            return _scratch.AsSpan(0, count);
        }

        private Page GetPage(long start)
        {
            if (_pages!.TryGetValue(start, out var page)) return page;
            var size = (int)Math.Min(PageSize, Math.Min(_length - start, _budget - _read));
            if (size <= 0) throw new InvalidDataException();
            var buffer = ArrayPool<byte>.Shared.Rent(size);
            var read = 0;
            try
            {
                _stream.Seek(checked(_origin + start), SeekOrigin.Begin);
                while (read < size)
                {
                    _token.ThrowIfCancellationRequested();
                    var amount = _stream.Read(buffer, read, size - read);
                    if (amount == 0) throw new EndOfStreamException();
                    read += amount;
                    _read += amount;
                }
                page = new(buffer, read);
                _pages.Add(start, page);
                return page;
            }
            catch
            {
                buffer.AsSpan(0, read).Clear();
                ArrayPool<byte>.Shared.Return(buffer);
                throw;
            }
        }

        public void Dispose()
        {
            _buffer.AsSpan(0, Math.Min(_read, _buffer.Length)).Clear();
            ArrayPool<byte>.Shared.Return(_buffer);
            if (_scratch.Length != 0)
            {
                _scratch.AsSpan().Clear();
                ArrayPool<byte>.Shared.Return(_scratch);
            }
            if (_pages != null)
                foreach (var page in _pages.Values)
                {
                    page.Buffer.AsSpan(0, page.Length).Clear();
                    ArrayPool<byte>.Shared.Return(page.Buffer);
                }
        }

        private readonly record struct Page(byte[] Buffer, int Length);
    }
}
