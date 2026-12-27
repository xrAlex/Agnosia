using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Agnosia.Android.Permissions.Apk;

internal sealed class ApkArchiveLimitException(string message) : IOException(message);

// Reads only the ZIP32 central directory and retains metadata for relevant entries.
// The caller owns the seekable source and must keep it open for the archive's lifetime.
internal sealed class ApkArchive : IDisposable
{
    private const int MaxEntries = 60_000;
    private const int MaxDirectoryBytes = 12 * 1024 * 1024;
    private const int MaxNameBytes = 4096;
    private const int MaxRelevantEntries = 8192;
    private const int MaxRelevantNameBytes = 2 * 1024 * 1024;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private const int EndSize = 22;
    private readonly Stream _source;
    private readonly CancellationToken _token;
    private int _open;
    private bool _disposed;

    public IReadOnlyList<ApkEntry> Entries { get; }

    public ApkArchive(Stream source, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead || !source.CanSeek) throw new ArgumentException("A seekable readable stream is required.", nameof(source));
        _source = source;
        _token = token;
        token.ThrowIfCancellationRequested();
        var end = FindEnd(source, token);
        if (end.Count > MaxEntries || end.Size > MaxDirectoryBytes)
            throw new ApkArchiveLimitException("ZIP directory exceeds the inspection limit.");
        if (end.Offset < 0 || end.Offset + end.Size != end.Position)
            throw new InvalidDataException("Invalid ZIP directory bounds.");

        source.Position = end.Offset;
        var directory = new DirectoryReader(source, end.Offset, end.Position, token);
        var entries = new List<ApkEntry>();
        var relevantNameBytes = 0;
        var names = new HashSet<string>(StringComparer.Ordinal);
        var offsets = new long[end.Count];
        var nameBuffer = new byte[MaxNameBytes];
        Span<byte> header = stackalloc byte[46];
        for (var i = 0; i < end.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            directory.Read(header);
            if (U32(header, 0) != 0x02014b50) throw new InvalidDataException("Invalid ZIP directory entry.");
            var flags = U16(header, 8);
            var method = U16(header, 10);
            var compressed = U32(header, 20);
            var length = U32(header, 24);
            var nameSize = U16(header, 28);
            var extraSize = U16(header, 30);
            var commentSize = U16(header, 32);
            var disk = U16(header, 34);
            var offset = U32(header, 42);
            if (disk != 0 || offset == uint.MaxValue || compressed == uint.MaxValue || length == uint.MaxValue)
                throw new InvalidDataException("Multi-disk and ZIP64 entries are unsupported.");
            if (offset + 30L > end.Offset) throw new InvalidDataException("Invalid local entry offset.");
            offsets[i] = offset;
            if (nameSize == 0) throw new InvalidDataException("Empty ZIP entry name.");
            if (nameSize > MaxNameBytes) throw new ApkArchiveLimitException("ZIP entry name exceeds the inspection limit.");
            var name = nameBuffer.AsSpan(0, nameSize);
            directory.Read(name);
            var remaining = (long)extraSize + commentSize;
            directory.Skip(remaining);

            if (!IsRelevant(name)) continue;
            if (entries.Count >= MaxRelevantEntries || nameSize > MaxRelevantNameBytes - relevantNameBytes)
                throw new ApkArchiveLimitException("Relevant ZIP entries exceed the inspection limit.");
            relevantNameBytes += nameSize;
            string fullName;
            try { fullName = StrictUtf8.GetString(name); }
            catch (DecoderFallbackException e) { throw new InvalidDataException("Invalid ZIP entry name.", e); }
            if (fullName.Contains('\\') || fullName.Contains('\0') ||
                fullName.Split('/').Any(part => part.Length == 0 || part is "." or "..") || !names.Add(fullName))
                throw new InvalidDataException("Unsafe or duplicate ZIP entry name.");
            entries.Add(new ApkEntry(this, fullName, name.ToArray(), length, compressed, flags, method, offset));
        }
        if (directory.Position != end.Position) throw new InvalidDataException("ZIP directory length mismatch.");
        Array.Sort(offsets);
        for (var i = 1; i < offsets.Length; i++)
            if (offsets[i - 1] == offsets[i]) throw new InvalidDataException("Overlapping ZIP entries.");
        foreach (var entry in entries)
        {
            var index = Array.BinarySearch(offsets, entry.Offset);
            entry.End = index + 1 < offsets.Length ? offsets[index + 1] : end.Offset;
        }
        Entries = entries;
    }

    private readonly record struct DirectoryEnd(long Position, long Offset, long Size, int Count);

    private static DirectoryEnd FindEnd(Stream source, CancellationToken token)
    {
        if (source.Length < EndSize) throw new InvalidDataException("Missing ZIP end record.");
        var size = (int)Math.Min(source.Length, EndSize + ushort.MaxValue);
        // Most APKs have no ZIP comment. Avoid reading 64 KiB in that case.
        Span<byte> last = stackalloc byte[EndSize];
        source.Position = source.Length - EndSize;
        source.ReadExactly(last);
        if (U32(last, 0) == 0x06054b50 && U16(last, 20) == 0) return ParseEnd(last, source.Length - EndSize);
        var tail = new byte[size];
        source.Position = source.Length - size;
        token.ThrowIfCancellationRequested();
        source.ReadExactly(tail);
        for (var i = size - EndSize; i >= 0; i--)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            var candidate = tail.AsSpan(i);
            if (U32(candidate, 0) == 0x06054b50 && U16(candidate, 20) == candidate.Length - EndSize)
                return ParseEnd(candidate, source.Length - size + i);
        }
        throw new InvalidDataException("Missing ZIP end record.");
    }

    private static DirectoryEnd ParseEnd(ReadOnlySpan<byte> bytes, long position)
    {
        var count = U16(bytes, 10);
        var size = U32(bytes, 12);
        var offset = U32(bytes, 16);
        if (U16(bytes, 4) != 0 || U16(bytes, 6) != 0 || U16(bytes, 8) != count)
            throw new InvalidDataException("Multi-disk ZIP is unsupported.");
        if (count == ushort.MaxValue || size == uint.MaxValue || offset == uint.MaxValue)
            throw new ApkArchiveLimitException("ZIP64 is outside the inspection limit.");
        return new(position, offset, size, count);
    }

    private static bool IsRelevant(ReadOnlySpan<byte> name) =>
        name.SequenceEqual("AndroidManifest.xml"u8) || name.EndsWith(".dex"u8) ||
        name.StartsWith("lib/"u8) && name.EndsWith(".so"u8);

    internal Stream Open(ApkEntry entry)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _token.ThrowIfCancellationRequested();
        if (entry.IsEncrypted || entry.Method is not (0 or 8) ||
            (entry.Flags & ~(0x0800 | 0x0008 | 0x0001 | 0x0006)) != 0 ||
            entry.Method == 0 && ((entry.Flags & 6) != 0 || entry.CompressedLength != entry.Length))
            throw new InvalidDataException("Encrypted or unsupported ZIP entry.");
        if (Interlocked.CompareExchange(ref _open, 1, 0) != 0)
            throw new InvalidOperationException("Only one APK entry may be read at a time.");
        try
        {
            _source.Position = entry.Offset;
            Span<byte> header = stackalloc byte[30];
            ReadWithin(_source, header, entry.End);
            if (U32(header, 0) != 0x04034b50 || U16(header, 6) != entry.Flags || U16(header, 8) != entry.Method)
                throw new InvalidDataException("Local ZIP header does not match its directory entry.");
            if ((entry.Flags & 8) == 0 && (U32(header, 18) != entry.CompressedLength || U32(header, 22) != entry.Length))
                throw new InvalidDataException("Local ZIP entry size does not match its directory entry.");
            var nameSize = U16(header, 26);
            var extraSize = U16(header, 28);
            if (nameSize != entry.NameBytes.Length) throw new InvalidDataException("Local ZIP entry name mismatch.");
            Span<byte> name = stackalloc byte[MaxNameBytes];
            ReadWithin(_source, name[..nameSize], entry.End);
            if (!name[..nameSize].SequenceEqual(entry.NameBytes)) throw new InvalidDataException("Local ZIP entry name mismatch.");
            if (extraSize > entry.End - _source.Position) throw new InvalidDataException("Invalid local ZIP extra data.");
            SkipLocalExtra(_source, extraSize);
            var start = _source.Position;
            if (entry.CompressedLength > entry.End - start) throw new InvalidDataException("Overlapping ZIP entry data.");
            var compressed = new SliceStream(_source, start, entry.CompressedLength, _token);
            if (entry.Method == 0) return new EntryStream(compressed, entry.Length, Release, _token);
            return new EntryStream(new DeflateStream(compressed, CompressionMode.Decompress), entry.Length, Release, _token);
        }
        catch { Release(); throw; }
    }

    private void Release() => Volatile.Write(ref _open, 0);
    public void Dispose() => _disposed = true;
    private static void SkipLocalExtra(Stream source, int count)
    {
        if (count == 0) return;
        if (count > 4096)
        {
            source.Position += count;
            return;
        }
        Span<byte> scratch = stackalloc byte[count];
        source.ReadExactly(scratch);
    }
    // Buffer directory reads so small records and extra fields do not repeatedly seek a FileStream.
    private sealed class DirectoryReader(Stream source, long start, long end, CancellationToken token)
    {
        private readonly byte[] _buffer = new byte[64 * 1024];
        private int _index;
        private int _count;
        public long Position { get; private set; } = start;
        public void Read(Span<byte> destination)
        {
            if (destination.Length > end - Position) throw new InvalidDataException("Truncated ZIP directory.");
            while (!destination.IsEmpty)
            {
                if (_index == _count) Fill();
                var take = Math.Min(destination.Length, _count - _index);
                _buffer.AsSpan(_index, take).CopyTo(destination);
                _index += take;
                Position += take;
                destination = destination[take..];
            }
        }
        public void Skip(long count)
        {
            if (count < 0 || count > end - Position) throw new InvalidDataException("Invalid ZIP entry length.");
            while (count > 0)
            {
                if (_index == _count) Fill();
                var take = (int)Math.Min(count, _count - _index);
                _index += take;
                Position += take;
                count -= take;
            }
        }
        private void Fill()
        {
            token.ThrowIfCancellationRequested();
            _index = 0;
            _count = source.Read(_buffer, 0, (int)Math.Min(_buffer.Length, end - Position));
            if (_count == 0) throw new InvalidDataException("Truncated ZIP directory.");
        }
    }

    private static void ReadWithin(Stream source, Span<byte> data, long end)
    {
        if (data.Length > end - source.Position) throw new InvalidDataException("Truncated ZIP record.");
        source.ReadExactly(data);
    }
    private static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    private sealed class SliceStream(Stream source, long start, long length, CancellationToken token) : Stream
    {
        private long _position;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => Seek(value, SeekOrigin.Begin); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            var count = (int)Math.Min(buffer.Length, length - _position);
            if (count == 0) return 0;
            var target = start + _position;
            if (source.Position != target) source.Position = target;
            var read = source.Read(buffer[..count]);
            if (read == 0) throw new InvalidDataException("Truncated ZIP entry data.");
            _position += read;
            return read;
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            long position;
            try { position = checked(origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _position + offset, SeekOrigin.End => length + offset, _ => throw new ArgumentOutOfRangeException(nameof(origin)) }); }
            catch (OverflowException e) { throw new IOException("Invalid seek.", e); }
            if (position < 0 || position > length) throw new IOException("Seek outside ZIP entry.");
            return _position = position;
        }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // Deflated entries are forward-only. Stored entries expose bounded seeking for ELF tables.
    private sealed class EntryStream(Stream inner, long length, Action release, CancellationToken token) : Stream
    {
        private long _position;
        private bool _disposed;
        private bool _verified;
        public override bool CanRead => !_disposed;
        public override bool CanSeek => !_disposed && inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => Seek(value, SeekOrigin.Begin); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();
            if (buffer.Length == 0) return 0;
            if (_position == length)
            {
                if (!_verified && !inner.CanSeek && inner.ReadByte() != -1)
                    throw new InvalidDataException("ZIP entry exceeds its declared size.");
                _verified = true;
                return 0;
            }
            var read = inner.Read(buffer[..(int)Math.Min(buffer.Length, length - _position)]);
            if (read == 0) throw new InvalidDataException("ZIP entry is shorter than its declared size.");
            _position += read;
            return read;
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();
            if (!inner.CanSeek) throw new NotSupportedException();
            return _position = inner.Seek(offset, origin);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                try { inner.Dispose(); }
                finally { release(); }
            }
            base.Dispose(disposing);
        }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

internal sealed class ApkEntry
{
    private readonly ApkArchive _archive;
    internal byte[] NameBytes { get; }
    internal uint Flags { get; }
    internal uint Method { get; }
    internal long Offset { get; }
    internal long End { get; set; }
    internal long CompressedLength { get; }
    public string FullName { get; }
    public long Length { get; }
    public bool IsEncrypted => (Flags & (1 | 0x40)) != 0;

    internal ApkEntry(ApkArchive archive, string name, byte[] nameBytes, long length,
        long compressedLength, uint flags, uint method, long offset)
    {
        _archive = archive;
        FullName = name;
        NameBytes = nameBytes;
        Length = length;
        CompressedLength = compressedLength;
        Flags = flags;
        Method = method;
        Offset = offset;
    }

    public Stream Open() => _archive.Open(this);
}
