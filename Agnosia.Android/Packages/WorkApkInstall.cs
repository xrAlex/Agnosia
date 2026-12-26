namespace Agnosia.Android.Packages;

internal static class WorkApkInstall
{
    // Keep APK-controlled text on one line. The version code is always displayed separately.
    public static string VersionName(string? name) => new((name ?? string.Empty)
        .Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) is not
            (System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
            or System.Globalization.UnicodeCategory.ParagraphSeparator)).Take(64).ToArray());

    public static void Copy(Stream input, Stream output, long maxBytes, CancellationToken cancellationToken)
    {
        // Reserve space for PackageInstaller's copy, including when the provider does not report a length.
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = input.Read(buffer);
            if (count == 0) break;
            total += count;
            if (total > maxBytes) throw new IOException("Not enough free space to stage this APK.");
            output.Write(buffer, 0, count);
        }
        if (total == 0) throw new InvalidDataException("Empty APK.");
    }
}
