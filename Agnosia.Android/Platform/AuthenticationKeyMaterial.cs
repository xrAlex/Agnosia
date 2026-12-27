using System.Security.Cryptography;

namespace Agnosia.Android.Platform;

internal static class AuthenticationKeyMaterial
{
    private const int KeyHexLength = 32 * 2;

    public static string Create() => RandomNumberGenerator.GetHexString(KeyHexLength, lowercase: false);

    public static bool IsValid(string? key) =>
        key is { Length: KeyHexLength } && key.All(char.IsAsciiHexDigit);
}
