namespace Agnosia.Android.Files;

internal static class AgnosiaFileShuttleFileName
{
    public static string AppendExtensionIfNeeded(
        string displayName,
        string? mimeType,
        bool isDirectory,
        Func<string, string?> extensionForMimeType,
        Func<string, string?> mimeTypeForExtension)
    {
        if (isDirectory || string.IsNullOrWhiteSpace(mimeType)
            || string.Equals(mimeType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
            return displayName;

        var preferred = extensionForMimeType(mimeType.ToLowerInvariant());
        if (string.IsNullOrWhiteSpace(preferred)
            || displayName.EndsWith("." + preferred, StringComparison.OrdinalIgnoreCase))
            return displayName;

        // Android picks one preferred extension even when several map to the same MIME type.
        var existing = Path.GetExtension(displayName).TrimStart('.');
        if (existing.Length > 0 && string.Equals(
                mimeTypeForExtension(existing.ToLowerInvariant()), mimeType, StringComparison.OrdinalIgnoreCase))
            return displayName;

        return displayName + "." + preferred;
    }
}
