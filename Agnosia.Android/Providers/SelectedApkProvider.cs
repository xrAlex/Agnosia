using Android.Content;
using AndroidUri = Android.Net.Uri;

namespace Agnosia.Android.Providers;

[ContentProvider([Authority], Exported = false, GrantUriPermissions = true)]
[MetaData("android.support.FILE_PROVIDER_PATHS", Resource = "@xml/selected_apk_paths")]
public sealed class SelectedApkProvider : AndroidX.Core.Content.FileProvider
{
    internal const string Authority = "com.agnosia.app.selectedapk";

    internal static AndroidUri? ReadGrantedUri(Intent intent)
    {
        var id = intent.GetStringExtra(AndroidCommandContract.ExtraSelectedApkId);
        if (!Guid.TryParseExact(id, "N", out _) || intent.ClipData is not { ItemCount: 1 } clip) return null;
        var uri = clip.GetItemAt(0)?.Uri;
        // Android may qualify the authority with the source user when forwarding ClipData.
        if (uri?.Scheme != "content" || uri.EncodedPath != $"/selected/{id}.apk"
            || uri.EncodedQuery is not null || uri.Fragment is not null) return null;
        var authority = uri.Authority;
        var separator = authority?.IndexOf('@') ?? -1;
        if (separator >= 0)
        {
            if (!int.TryParse(authority![..separator], out var user) || user < 0) return null;
            authority = authority[(separator + 1)..];
        }
        return authority == Authority ? uri : null;
    }
}
