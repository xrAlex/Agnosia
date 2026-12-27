using System.Buffers.Binary;
using System.Text;
using Agnosia.Android.Permissions.Apk;
using Xunit;

namespace Agnosia.Unit.AndroidApi.Permissions;

public sealed class ElfPrivacyReaderTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Reads_dynamic_symbols_of_both_classes_from_a_nonseekable_stream(bool wide, bool gnuHash)
    {
        var elf = Image(wide, gnuHash);
        using var stream = new ForwardStream(elf);
        var result = ElfPrivacyReader.Read(stream, elf.Length, TestContext.Current.CancellationToken);
        Assert.True(result.Inspected);
        Assert.True(result.Complete);
        Assert.Equal(NativeSignals.Jni | NativeSignals.LibraryLoading | NativeSignals.ProcessExecution |
                     NativeSignals.SymbolLookup | NativeSignals.Debugging, result.Signals);
        Assert.True(stream.BytesRead < elf.Length);
        Assert.Equal(stream.BytesRead, result.BytesRead);
    }

    [Fact]
    public void Strings_without_dynamic_symbols_are_not_evidence()
    {
        var elf = Image(true, false);
        // All entries are defined local objects, and the same strings remain in the file.
        for (var i = 1; i <= 8; i++) elf[0x240 + i * 24 + 4] = 1;
        using var stream = new ForwardStream(elf);
        var result = ElfPrivacyReader.Read(stream, elf.Length, TestContext.Current.CancellationToken);
        Assert.True(result.Complete);
        Assert.Equal(NativeSignals.None, result.Signals);
    }

    [Fact]
    public void Truncated_and_out_of_range_tables_are_incomplete()
    {
        var elf = Image(true, false);
        using (var truncated = new ForwardStream(elf[..0x250]))
            Assert.False(ElfPrivacyReader.Read(truncated, elf.Length, TestContext.Current.CancellationToken).Complete);
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(0x108 + 16 * 2), ulong.MaxValue);
        using var bad = new ForwardStream(elf);
        var result = ElfPrivacyReader.Read(bad, elf.Length, TestContext.Current.CancellationToken);
        Assert.True(result.Inspected);
        Assert.False(result.Complete);
    }

    [Fact]
    public void Prefix_limit_and_cancellation_are_enforced()
    {
        var elf = Image(true, false);
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(0x108 + 16 * 2), 0x1000 + ElfPrivacyReader.MaxPrefixBytes);
        using var stream = new ForwardStream(elf);
        var result = ElfPrivacyReader.Read(stream, (long)ElfPrivacyReader.MaxPrefixBytes * 2,
            TestContext.Current.CancellationToken);
        Assert.False(result.Complete);
        Assert.InRange(stream.BytesRead, 0, ElfPrivacyReader.MaxPrefixBytes);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => ElfPrivacyReader.Read(stream, elf.Length, cancelled.Token));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    [InlineData(64)]
    [InlineData(600)]
    public void Caller_budget_limits_actual_stream_reads(int budget)
    {
        var elf = Image(true, false);
        using var stream = new ForwardStream(elf);
        var result = ElfPrivacyReader.Read(stream, elf.Length, TestContext.Current.CancellationToken, budget);
        Assert.False(result.Complete);
        Assert.InRange(result.BytesRead, 0, budget);
        Assert.Equal(stream.BytesRead, result.BytesRead);
    }

    [Fact]
    public void Conflicting_load_segments_do_not_resolve_virtual_addresses()
    {
        var elf = Image(true, false);
        // Introduce a second PT_LOAD with an overlapping virtual range and a different file offset.
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(56), 3);
        var ph = elf.AsSpan(64 + 2 * 56, 56);
        BinaryPrimitives.WriteUInt32LittleEndian(ph, 1);
        BinaryPrimitives.WriteUInt64LittleEndian(ph[8..], 0x80);
        BinaryPrimitives.WriteUInt64LittleEndian(ph[16..], 0x1000);
        BinaryPrimitives.WriteUInt64LittleEndian(ph[32..], 0x600);
        using var stream = new ForwardStream(elf);
        Assert.False(ElfPrivacyReader.Read(stream, elf.Length, TestContext.Current.CancellationToken).Complete);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Seekable_stream_reads_distant_tables_within_actual_byte_budget(bool wide, bool gnu)
    {
        var image = Image(wide, gnu);
        const int shift = 3 * 1024 * 1024;
        var distant = new byte[shift + image.Length];
        image.AsSpan(0, 0x100).CopyTo(distant);
        image.AsSpan(0x100).CopyTo(distant.AsSpan(shift + 0x100));
        var word = wide ? 8 : 4;
        void Word(int offset, ulong value)
        {
            if (wide) BinaryPrimitives.WriteUInt64LittleEndian(distant.AsSpan(offset), value);
            else BinaryPrimitives.WriteUInt32LittleEndian(distant.AsSpan(offset), checked((uint)value));
        }
        var header = wide ? 64 : 52;
        var phSize = wide ? 56 : 32;
        Word(header + (wide ? 32 : 16), (ulong)distant.Length);
        var dynamicPh = header + phSize;
        Word(dynamicPh + (wide ? 8 : 4), shift + 0x100);
        Word(dynamicPh + (wide ? 16 : 8), shift + 0x1100);
        foreach (var tagIndex in new[] { 0, 1, 2 })
        {
            var valueOffset = shift + 0x100 + tagIndex * word * 2 + word;
            var value = wide ? BinaryPrimitives.ReadUInt64LittleEndian(distant.AsSpan(valueOffset))
                : BinaryPrimitives.ReadUInt32LittleEndian(distant.AsSpan(valueOffset));
            Word(valueOffset, value + shift);
        }

        using var stream = new CountingSeekStream(distant);
        const int budget = 128 * 1024;
        var result = ElfPrivacyReader.Read(stream, distant.Length, TestContext.Current.CancellationToken, budget);
        Assert.True(result.Complete);
        Assert.Equal(NativeSignals.Jni | NativeSignals.LibraryLoading | NativeSignals.ProcessExecution |
                     NativeSignals.SymbolLookup | NativeSignals.Debugging, result.Signals);
        Assert.Equal(stream.ReadBytes, result.BytesRead);
        Assert.InRange(result.BytesRead, 1, budget);
        Assert.True(stream.ReadBytes < shift);
        Assert.InRange(stream.ReadCalls, 1, 20);

        using var forward = new ForwardStream(distant);
        var limited = ElfPrivacyReader.Read(forward, distant.Length, TestContext.Current.CancellationToken, budget);
        Assert.False(limited.Complete);
        Assert.InRange(limited.BytesRead, 0, budget);
    }

    [Fact]
    public void Seekable_stream_respects_small_budget_and_nonzero_origin()
    {
        var image = Image(true, false);
        var bytes = new byte[image.Length + 37];
        image.CopyTo(bytes, 37);
        using var stream = new CountingSeekStream(bytes) { Position = 37 };
        var result = ElfPrivacyReader.Read(stream, image.Length, TestContext.Current.CancellationToken, 512);
        Assert.False(result.Complete);
        Assert.InRange(result.BytesRead, 0, 512);
        Assert.Equal(stream.ReadBytes, result.BytesRead);
        stream.Position = 37;
        result = ElfPrivacyReader.Read(stream, image.Length, TestContext.Current.CancellationToken);
        Assert.True(result.Complete);
    }

    private sealed class CountingSeekStream(byte[] bytes) : MemoryStream(bytes)
    {
        public int ReadBytes { get; private set; }
        public int ReadCalls { get; private set; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, count);
            ReadBytes += read;
            ReadCalls++;
            return read;
        }
    }

    internal static byte[] Image(bool wide, bool gnu)
    {
        var bytes = new byte[0x1000];
        void W16(int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), value);
        void W32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
        void W64(int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(offset), value);
        void Word(int offset, ulong value) { if (wide) W64(offset, value); else W32(offset, checked((uint)value)); }
        "\u007fELF"u8.CopyTo(bytes);
        bytes[4] = wide ? (byte)2 : (byte)1;
        bytes[5] = bytes[6] = 1;
        W16(16, 3);
        W32(20, 1);
        var header = wide ? 64 : 52;
        var phSize = wide ? 56 : 32;
        var word = wide ? 8 : 4;
        Word(wide ? 32 : 28, (uint)header);
        W16(wide ? 54 : 42, (ushort)phSize);
        W16(wide ? 56 : 44, 2);
        void Program(int pos, uint type, uint offset, uint size)
        {
            W32(pos, type);
            Word(pos + (wide ? 8 : 4), offset);
            Word(pos + (wide ? 16 : 8), 0x1000 + offset);
            Word(pos + (wide ? 32 : 16), size);
        }
        Program(header, 1, 0, (uint)bytes.Length);
        Program(header + phSize, 2, 0x100, (uint)(6 * word * 2));
        var tags = new (ulong Tag, ulong Value)[] {
            (gnu ? 0x6ffffef5UL : 4UL, 0x1200), (5, 0x1400), (6, 0x1240),
            (10, 0x200), (11, (ulong)(wide ? 24 : 16)), (0, 0) };
        for (var i = 0; i < tags.Length; i++)
        {
            Word(0x100 + i * word * 2, tags[i].Tag);
            Word(0x100 + i * word * 2 + word, tags[i].Value);
        }
        var names = new[] { "dlopen", "dlsym", "system", "ptrace", "JNI_OnLoad", "Java_com_test", "unrelated", "RegisterNatives" };
        if (gnu)
        {
            W32(0x200, 1); W32(0x204, 1); W32(0x208, 1);
            var buckets = 0x210 + word;
            W32(buckets, 1);
            for (var i = 0; i < names.Length; i++) W32(buckets + 4 + i * 4, i == names.Length - 1 ? 1u : 0u);
        }
        else { W32(0x200, 1); W32(0x204, (uint)names.Length + 1); }
        var textOffset = 1;
        for (var i = 0; i < names.Length; i++)
        {
            var symbol = 0x240 + (i + 1) * (wide ? 24 : 16);
            W32(symbol, (uint)textOffset);
            bytes[symbol + (wide ? 4 : 12)] = 0x12;
            if (i is 4 or 5) W16(symbol + (wide ? 6 : 14), 1);
            textOffset += Encoding.ASCII.GetBytes(names[i], bytes.AsSpan(0x400 + textOffset)) + 1;
        }
        return bytes;
    }

    private sealed class ForwardStream(byte[] bytes) : Stream
    {
        public int BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var amount = Math.Min(Math.Min(count, 19), bytes.Length - BytesRead);
            bytes.AsSpan(BytesRead, amount).CopyTo(buffer.AsSpan(offset));
            BytesRead += amount;
            return amount;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
