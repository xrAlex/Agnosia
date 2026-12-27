using Agnosia.Android.Platform;
using Xunit;

namespace Agnosia.Unit.Android.Platform;

public sealed class AuthenticationKeyMaterialTests
{
    [Fact]
    public void Create_returns_distinct_32_byte_hex_keys()
    {
        var first = AuthenticationKeyMaterial.Create();
        var second = AuthenticationKeyMaterial.Create();

        Assert.Equal(32, Convert.FromHexString(first).Length);
        Assert.Equal(32, Convert.FromHexString(second).Length);
        Assert.Equal(first, Convert.ToHexString(Convert.FromHexString(first)));
        Assert.True(AuthenticationKeyMaterial.IsValid(first));
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void IsValid_accepts_exactly_32_bytes_of_hex_key_material()
    {
        Assert.True(AuthenticationKeyMaterial.IsValid(new string('A', 64)));
        Assert.True(AuthenticationKeyMaterial.IsValid(string.Concat(Enumerable.Repeat("0123456789aBcDeF", 4))));
        Assert.False(AuthenticationKeyMaterial.IsValid(new string('Ａ', 64)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-hex")]
    [InlineData("00")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAG")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void IsValid_rejects_missing_malformed_or_wrong_length_key_material(string? value)
    {
        Assert.False(AuthenticationKeyMaterial.IsValid(value));
    }
}
