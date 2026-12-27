using System.Text;
using System.Text.Json;
using Agnosia.Android.Api.Serialization;

namespace Agnosia.Android.Api.Platform;

public static class AppInventoryPayloadPager
{
    public static AppInventoryPayloadPage CreatePage(
        IReadOnlyList<AppServiceModel> apps,
        int offset,
        int limit,
        int maxJsonBytes)
    {
        ArgumentNullException.ThrowIfNull(apps);

        var totalCount = apps.Count;
        var safeOffset = Math.Clamp(offset, 0, totalCount);
        var remainingCount = totalCount - safeOffset;
        if (remainingCount == 0)
            return new AppInventoryPayloadPage([], "[]", safeOffset, safeOffset, false, totalCount, 2);

        var maxItems = limit <= 0
            ? remainingCount
            : Math.Min(limit, remainingCount);
        var pageItems = new List<AppServiceModel>(maxItems);
        var json = new StringBuilder("[");
        var jsonBytes = 2; // Both array brackets, even before the first item.
        var effectiveMaxJsonBytes = maxJsonBytes <= 0 ? int.MaxValue : maxJsonBytes;

        for (var index = 0; index < maxItems; index++)
        {
            var app = apps[safeOffset + index];
            var itemJson = JsonSerializer.Serialize(app, AndroidApiJsonContext.Default.AppServiceModel);
            var candidateBytes = jsonBytes + Encoding.UTF8.GetByteCount(itemJson) + (index == 0 ? 0 : 1);
            // An oversized first item must still advance the page.
            if (candidateBytes > effectiveMaxJsonBytes && index != 0) break;

            if (index != 0) json.Append(',');
            json.Append(itemJson);
            pageItems.Add(app);
            jsonBytes = candidateBytes;
            if (jsonBytes >= effectiveMaxJsonBytes) break;
        }

        var nextOffset = safeOffset + pageItems.Count;
        return new AppInventoryPayloadPage(
            pageItems,
            json.Append(']').ToString(),
            safeOffset,
            nextOffset,
            nextOffset < totalCount,
            totalCount,
            jsonBytes);
    }
}

public sealed record AppInventoryPayloadPage(
    IReadOnlyList<AppServiceModel> Apps,
    string Json,
    int Offset,
    int NextOffset,
    bool HasMore,
    int TotalCount,
    int JsonUtf8Bytes);
