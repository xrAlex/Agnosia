using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Agnosia.Android.Permissions.Apk;
using Xunit;

namespace Agnosia.Unit.AndroidApi.Permissions;

public sealed class ApkArchiveTests
{
    private static MemoryStream MakeArchive(params (string Name, byte[] Data, CompressionLevel Compression)[] files)
    {
        var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, data, compression) in files)
            {
                using var stream = zip.CreateEntry(name, compression).Open();
                stream.Write(data);
            }
        memory.Position = 0;
        return memory;
    }

    [Theory]
    [InlineData(CompressionLevel.NoCompression)]
    [InlineData(CompressionLevel.Optimal)]
    public void Reads_only_relevant_entries_and_enforces_single_reader(CompressionLevel compression)
    {
        using var source = MakeArchive(("AndroidManifest.xml", [1, 2], compression),
            ("classes.dex", [3, 4, 5], compression), ("lib/arm64-v8a/libtest.so", [6], compression),
            ("assets/ignored", [7], compression));
        using var archive = new ApkArchive(source, TestContext.Current.CancellationToken);
        Assert.Equal(["AndroidManifest.xml", "classes.dex", "lib/arm64-v8a/libtest.so"], archive.Entries.Select(e => e.FullName));
        using (var stream = archive.Entries[1].Open())
        {
            Assert.Equal(3, stream.Length);
            Assert.Throws<InvalidOperationException>(() => archive.Entries[0].Open());
            using var result = new MemoryStream();
            stream.CopyTo(result);
            Assert.Equal([3, 4, 5], result.ToArray());
        }
        using var next = archive.Entries[0].Open();
        Assert.Equal(1, next.ReadByte());
    }

    [Fact]
    public void Stored_entries_support_bounded_seeking()
    {
        using var source = MakeArchive(("lib/arm64-v8a/libtest.so", [1, 2, 3, 4], CompressionLevel.NoCompression));
        using var archive = new ApkArchive(source, TestContext.Current.CancellationToken);
        using var stream = archive.Entries.Single().Open();
        Assert.True(stream.CanSeek);
        Assert.Equal(2, stream.Seek(-2, SeekOrigin.End));
        Assert.Equal(3, stream.ReadByte());
        Assert.Throws<IOException>(() => stream.Seek(5, SeekOrigin.Begin));
        Assert.Throws<IOException>(() => stream.Seek(-1, SeekOrigin.Begin));
        Assert.Equal(4, stream.ReadByte());
        Assert.Equal(-1, stream.ReadByte());
    }

    [Fact]
    public void Large_directory_is_streamed_and_only_relevant_entries_retained()
    {
        using var source = new MemoryStream();
        using (var zip = new ZipArchive(source, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i < 47_000; i++)
                zip.CreateEntry($"assets/files/long-resource-name-for-directory/{i:D6}.dat", CompressionLevel.NoCompression);
            using var stream = zip.CreateEntry("classes.dex").Open();
            stream.WriteByte(42);
        }
        Assert.True(source.Length > 4 * 1024 * 1024);
        source.Position = 0;
        using var archive = new ApkArchive(source, TestContext.Current.CancellationToken);
        using var dex = Assert.Single(archive.Entries).Open();
        Assert.Equal(42, dex.ReadByte());
    }

    [Fact]
    public void Rejects_local_name_mismatch_and_overlapping_offsets()
    {
        using var source = MakeArchive(("classes.dex", [1], CompressionLevel.NoCompression),
            ("classes2.dex", [2], CompressionLevel.NoCompression));
        var bytes = source.ToArray();
        bytes[30] ^= 1;
        using (var modified = new MemoryStream(bytes))
        using (var archive = new ApkArchive(modified, TestContext.Current.CancellationToken))
            Assert.Throws<InvalidDataException>(() => archive.Entries[0].Open());

        bytes = source.ToArray();
        var first = bytes.AsSpan().IndexOf("PK\x01\x02"u8);
        var second = first + 4 + bytes.AsSpan(first + 4).IndexOf("PK\x01\x02"u8);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(second + 42, 4), 0);
        using var overlap = new MemoryStream(bytes);
        Assert.Throws<InvalidDataException>(() => new ApkArchive(overlap, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Rejects_truncation_and_isolates_unsupported_entries()
    {
        using var source = MakeArchive(("classes.dex", [1, 2], CompressionLevel.NoCompression),
            ("AndroidManifest.xml", [7], CompressionLevel.NoCompression));
        var bytes = source.ToArray();
        using (var truncated = new MemoryStream(bytes[..^1]))
            Assert.Throws<InvalidDataException>(() => new ApkArchive(truncated, TestContext.Current.CancellationToken));
        var central = bytes.AsSpan().IndexOf("PK\x01\x02"u8);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(central + 10, 2), 99);
        using var unsupported = new MemoryStream(bytes);
        using var archive = new ApkArchive(unsupported, TestContext.Current.CancellationToken);
        Assert.Throws<InvalidDataException>(() => archive.Entries[0].Open());
        using var manifest = archive.Entries[1].Open();
        Assert.Equal(7, manifest.ReadByte());
    }

    [Fact]
    public void Unsupported_flags_are_isolated_to_their_entry()
    {
        using var source = MakeArchive(("classes.dex", [1], CompressionLevel.NoCompression),
            ("AndroidManifest.xml", [7], CompressionLevel.NoCompression));
        var bytes = source.ToArray();
        var central = bytes.AsSpan().IndexOf("PK\x01\x02"u8);
        bytes[central + 9] |= 0x20;
        using var modified = new MemoryStream(bytes);
        using var archive = new ApkArchive(modified, TestContext.Current.CancellationToken);
        Assert.Throws<InvalidDataException>(() => archive.Entries[0].Open());
        using var manifest = archive.Entries[1].Open();
        Assert.Equal(7, manifest.ReadByte());
    }

    [Fact]
    public void Encrypted_entries_are_reported_and_cannot_be_opened()
    {
        using var source = MakeArchive(("classes.dex", [1], CompressionLevel.NoCompression));
        var bytes = source.ToArray();
        var central = bytes.AsSpan().IndexOf("PK\x01\x02"u8);
        bytes[6] |= 1;
        bytes[central + 8] |= 1;
        using var modified = new MemoryStream(bytes);
        using var archive = new ApkArchive(modified, TestContext.Current.CancellationToken);
        var entry = Assert.Single(archive.Entries);
        Assert.True(entry.IsEncrypted);
        Assert.Throws<InvalidDataException>(() => entry.Open());
    }

    [Fact]
    public void Cancellation_is_observed_while_opening_and_reading()
    {
        using var source = MakeArchive(("classes.dex", [1, 2], CompressionLevel.Optimal));
        using var cancellation = new CancellationTokenSource();
        using var archive = new ApkArchive(source, cancellation.Token);
        using var entry = archive.Entries[0].Open();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => entry.ReadByte());
        Assert.Throws<OperationCanceledException>(() => new ApkArchive(source, cancellation.Token));
    }
}
