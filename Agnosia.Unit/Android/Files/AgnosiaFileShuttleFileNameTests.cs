using Agnosia.Android.Files;
using Xunit;

namespace Agnosia.Unit.Android.Files;

public sealed class AgnosiaFileShuttleFileNameTests
{
    [Theory]
    [InlineData("qa-sample.jpeg", "image/jpeg", "qa-sample.jpeg")]
    [InlineData("camera.2026.JPEG", "IMAGE/JPEG", "camera.2026.JPEG")]
    [InlineData("photo.JPG", "image/jpeg", "photo.JPG")]
    [InlineData("index.htm", "text/html", "index.htm")]
    [InlineData("photo", "image/jpeg", "photo.jpg")]
    [InlineData("photo.png", "image/jpeg", "photo.png.jpg")]
    [InlineData("package.apk", "application/vnd.android.package-archive", "package.apk")]
    [InlineData("file", "application/octet-stream", "file")]
    [InlineData("opaque.bin", "application/x-unknown", "opaque.bin")]
    [InlineData("no-type", null, "no-type")]
    public void Extension_matches_the_declared_content_type(string name, string? mimeType, string expected)
    {
        var result = AgnosiaFileShuttleFileName.AppendExtensionIfNeeded(name, mimeType, false,
            type => type switch
            {
                "image/jpeg" => "jpg",
                "text/html" => "html",
                "application/vnd.android.package-archive" => "apk",
                "application/octet-stream" => "bin",
                _ => null
            },
            extension => extension switch
            {
                "jpeg" => "image/jpeg",
                "htm" => "text/html",
                "png" => "image/png",
                _ => null
            });

        Assert.Equal(expected, result);
    }

    [Fact]
    public void Directory_names_do_not_require_a_mime_lookup()
    {
        Assert.Equal("test.folder", AgnosiaFileShuttleFileName.AppendExtensionIfNeeded(
            "test.folder", "vnd.android.document/directory", true,
            _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException()));
    }
}
