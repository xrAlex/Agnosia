using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Gateways;

internal static class AndroidProfileCommandJson
{
    private const string LogTag = "AgnosiaProfileCommand";

    public static T? Deserialize<T>(string? raw, JsonTypeInfo<T> typeInfo, string description) where T : class
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        try
        {
            return JsonSerializer.Deserialize(raw, typeInfo);
        }
        catch (JsonException exception)
        {
            Log.Warn(LogTag, $"Failed to deserialize {description}: {exception.Message}");
            return null;
        }
    }
}
