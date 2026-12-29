using System.Security.Cryptography;
using System.Text;
using Android.Content;
using Android.Graphics;
using Path = System.IO.Path;

namespace Agnosia.Android.Widgets;

// The work profile has its own cache. Keep only the icons explicitly supplied
// by the catalog in the personal profile so widget rendering needs no IPC.
internal static class WidgetIconStore
{
    private const int MaxSize = 144;
    private const int MaxEncodedBytes = 256 * 1024;

    internal static bool HasIcon(Context context, long profileSerial, WidgetApp app) =>
        File.Exists(GetPath(context, profileSerial, app));

    internal static byte[]? Read(Context context, long profileSerial, WidgetApp app)
    {
        var path = GetPath(context, profileSerial, app);
        if (path is null) return null;

        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return null;
            if (file.Length is > 0 and <= MaxEncodedBytes)
            {
                var bytes = File.ReadAllBytes(path);
                if (IsSmallIcon(bytes)) return bytes;
            }
            DeleteFile(path);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                           || AndroidRecoverableException.IsMatch(exception))
        {
            return null;
        }
    }

    // A missing icon must not overwrite a previously cached one.
    internal static void Save(Context context, long profileSerial, WidgetApp app, byte[]? iconPng)
    {
        if (iconPng is not { Length: > 0 and <= MaxEncodedBytes }) return;
        var path = GetPath(context, profileSerial, app);
        if (path is null) return;

        string? temporaryPath = null;
        try
        {
            if (!IsSmallIcon(iconPng)) return;

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temporaryPath, iconPng);
            File.Move(temporaryPath, path, overwrite: true);
            temporaryPath = null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                           || AndroidRecoverableException.IsMatch(exception))
        {
            // The widget can render a placeholder when the cache is unavailable.
        }
        finally
        {
            if (temporaryPath is not null) DeleteFile(temporaryPath);
        }
    }

    internal static void Remove(Context context, long profileSerial, WidgetApp app)
    {
        var path = GetPath(context, profileSerial, app);
        if (path is not null) DeleteFile(path);
    }

    private static bool IsSmallIcon(byte[] bytes)
    {
        using var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
        BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, bounds)?.Dispose();
        return bounds.OutWidth is > 0 and <= MaxSize && bounds.OutHeight is > 0 and <= MaxSize;
    }

    private static string? GetPath(Context context, long profileSerial, WidgetApp app)
    {
        var packageName = app.PackageName;
        if (profileSerial < 0 || string.IsNullOrWhiteSpace(packageName) || packageName.Length > 255
            || context.CacheDir?.AbsolutePath is not { Length: > 0 } root)
            return null;

        var identity = $"{profileSerial}:{packageName}";
        if (app.VersionCode != 0) identity += $":{app.VersionCode}";
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return Path.Combine(root, "widget-icons", key + ".png");
    }

    private static void DeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
