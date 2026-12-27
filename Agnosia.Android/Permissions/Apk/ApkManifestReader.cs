using System.Buffers.Binary;
using AlphaOmega.Debug;

namespace Agnosia.Android.Permissions.Apk;

internal sealed record ManifestTargets(string[] Packages, bool QueriesVpnServices, bool HasMapIntent,
    bool HasCalculatorIntent);

internal static class ApkManifestReader
{
    private const string AndroidNamespace = "http://schemas.android.com/apk/res/android";
    internal const int MaxBytes = 2 * 1024 * 1024;

    public static ManifestTargets Read(byte[] data, CancellationToken token)
    {
        ValidateBounds(data);
        using var file = new AxmlFile(StreamLoader.FromMemory(data));
        var strings = file.Strings;
        var path = new List<string>(8);
        var targets = new HashSet<string>(StringComparer.Ordinal);
        var vpn = false;
        var maps = false;
        var calculator = false;
        var mainAction = false;
        var mapsCategory = false;
        var calculatorCategory = false;
        var seenRoot = false;
        foreach (var chunk in file.ReadXmlChunks())
        {
            token.ThrowIfCancellationRequested();
            if (chunk.EndTag is { } end)
            {
                if (path.Count == 0 || path[^1] != strings[end.tagName]) throw new InvalidDataException();
                if (path is ["manifest", "application", "activity" or "activity-alias", "intent-filter"])
                {
                    maps |= mainAction && mapsCategory;
                    calculator |= mainAction && calculatorCategory;
                    mainAction = mapsCategory = calculatorCategory = false;
                }
                path.RemoveAt(path.Count - 1);
                continue;
            }
            if (chunk.StartTag is not { } start) continue;
            var tag = strings[start.tagName];
            if (path.Count == 0)
            {
                if (tag != "manifest" || seenRoot) throw new InvalidDataException();
                seenRoot = true;
            }
            if (path.Count >= 64) throw new InvalidDataException();
            path.Add(tag);
            if (tag is not ("package" or "action" or "category")) continue;
            foreach (var attribute in chunk.Attributes)
            {
                if (attribute.NamespaceIndex < 0 || strings[attribute.NamespaceIndex] != AndroidNamespace ||
                    (int)attribute.ValueType != 3) continue; // TYPE_STRING
                var name = strings[attribute.NameIndex];
                var value = strings[attribute.Data];
                if (name == "name" && path is ["manifest", "queries", "package"] && value.Length is > 0 and <= 255)
                    targets.Add(value);
                if (name == "name" && path is ["manifest", "queries", "intent", "action"] && value == "android.net.VpnService")
                    vpn = true;
                // A geo: link handler alone is not enough to identify a navigation app.
                if (name == "name" && path is ["manifest", "application", "activity" or "activity-alias", "intent-filter", _])
                {
                    mainAction |= tag == "action" && value == "android.intent.action.MAIN";
                    mapsCategory |= tag == "category" && value == "android.intent.category.APP_MAPS";
                    calculatorCategory |= tag == "category" && value == "android.intent.category.APP_CALCULATOR";
                }
            }
        }
        if (!seenRoot || path.Count != 0) throw new InvalidDataException();
        return new(targets.Order(StringComparer.Ordinal).ToArray(), vpn, maps, calculator);
    }

    // AlphaOmega allocates tables from on-disk counts and advances by the chunk's declared size.
    // Check these before allowing the parser to iterate even on an incomplete archive.
    private static void ValidateBounds(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 36 or > MaxBytes || Int(data, 0) != 0x00080003 || Int(data, 4) != data.Length ||
            Int(data, 8) != 0x001C0001) throw new InvalidDataException();
        int poolSize = Int(data, 12), count = Int(data, 16), stringsStart = Int(data, 28);
        if (count is < 1 or > 32768 || poolSize > data.Length - 8 || Int(data, 20) != 0 ||
            stringsStart != 28 + count * 4 || stringsStart > poolSize) throw new InvalidDataException();

        var utf8 = (Int(data, 24) & 0x100) != 0;
        var pool = data.Slice(8 + stringsStart, poolSize - stringsStart);
        var stringBudget = 2 * MaxBytes;
        for (var i = 0; i < count; ++i)
        {
            var offset = Int(data, 36 + 4 * i);
            if (offset < 0 || offset > pool.Length - 2) throw new InvalidDataException();
            int bytes;
            if (utf8)
            {
                _ = ReadLength(pool, ref offset);
                bytes = ReadLength(pool, ref offset);
            }
            else
            {
                bytes = Short(pool, offset) * 2;
                offset += 2;
                if (bytes > 65534) throw new InvalidDataException();
            }
            if (bytes > pool.Length - offset || (stringBudget -= bytes) < 0) throw new InvalidDataException();
        }

        for (var pos = 8 + poolSize; pos < data.Length;)
        {
            var remaining = data[pos..];
            if (remaining.Length < 8) throw new InvalidDataException();
            int type = Short(remaining, 0), header = Short(remaining, 2), size = Int(remaining, 4);
            if (header < 8 || size < header || size > remaining.Length) throw new InvalidDataException();
            if (type == 0x0102 && (header != 16 || size < 36 || Short(remaining, 24) != 20 ||
                Short(remaining, 26) != 20 || 36 + Short(remaining, 28) * 20 > size))
                throw new InvalidDataException();
            pos += size;
        }
    }

    private static int ReadLength(ReadOnlySpan<byte> pool, ref int offset)
    {
        var first = pool[offset++];
        return first < 128 ? first : (first & 127) << 8 | pool[offset++];
    }

    private static int Int(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);
    private static int Short(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
}
