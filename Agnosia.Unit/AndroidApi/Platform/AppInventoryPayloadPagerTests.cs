using Agnosia.Android.Api.Platform;
using Agnosia.Models;
using Agnosia.Android.Api.Serialization;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Agnosia.Unit.AndroidApi.Platform;

public sealed class AppInventoryPayloadPagerTests
{
    [Fact]
    public void Inventory_json_preserves_package_version_findings_and_evaluation_time()
    {
        var timestamp = new DateTimeOffset(2026, 9, 26, 11, 32, 0, TimeSpan.Zero);
        var model = new AppServiceModel
        {
            PackageName = "org.example.risk",
            Label = "Risk",
            VersionCode = 4_294_967_301,
            PermissionRiskFindings = [new("CR-LOC-BG-01", AppPermissionRiskLevel.Critical,
                [new("android.permission.INTERNET", AppPermissionRiskEvidenceState.Declared)])],
            PermissionRiskEvaluatedAtUtc = timestamp,
            PermissionRiskUnavailableChecks = ["android.observed.MediaProjection"]
        };
        var json = JsonSerializer.Serialize(new List<AppServiceModel> { model }, AndroidApiJsonContext.Default.ListAppServiceModel);
        var result = JsonSerializer.Deserialize(json, AndroidApiJsonContext.Default.ListAppServiceModel)![0];
        Assert.Equal(model.VersionCode, result.VersionCode);
        Assert.Equal(timestamp, result.PermissionRiskEvaluatedAtUtc);
        Assert.Single(result.PermissionRiskFindings);
        Assert.Equal(model.PermissionRiskUnavailableChecks, result.PermissionRiskUnavailableChecks);
    }

    [Fact]
    public void CreatePage_counts_escaped_json_and_separators_at_the_exact_byte_limit()
    {
        var apps = new[] { Model(0, "skip"), Model(1, "Карта \"🌎\""), Model(2, "a\\b\nc"), Model(3, "next") };
        var expected = JsonSerializer.Serialize([apps[1], apps[2]], AndroidApiJsonContext.Default.ListAppServiceModel);
        var budget = Encoding.UTF8.GetByteCount(expected);

        var page = AppInventoryPayloadPager.CreatePage(apps, 1, 0, budget);
        Assert.Equal(expected, page.Json);
        Assert.Equal(budget, page.JsonUtf8Bytes);
        Assert.Equal(apps[1..3], page.Apps);
        Assert.Equal(3, page.NextOffset);
        Assert.True(page.HasMore);

        var smaller = AppInventoryPayloadPager.CreatePage(apps, 1, 0, budget - 1);
        Assert.Same(apps[1], Assert.Single(smaller.Apps));
        Assert.Equal(2, smaller.NextOffset);
        Assert.Equal(JsonSerializer.Serialize([apps[1]], AndroidApiJsonContext.Default.ListAppServiceModel), smaller.Json);
        Assert.Equal(Encoding.UTF8.GetByteCount(smaller.Json), smaller.JsonUtf8Bytes);
    }

    [Fact]
    public void CreatePage_preserves_the_wire_format_with_independent_item_and_byte_limits()
    {
        var apps = Enumerable.Range(0, 12).Select(index => Model(index, "тест")).ToList();
        var first = AppInventoryPayloadPager.CreatePage(apps, -1, 3, 0);
        Assert.Equal(JsonSerializer.Serialize(apps[..3], AndroidApiJsonContext.Default.ListAppServiceModel), first.Json);
        Assert.Equal(0, first.Offset);
        Assert.Equal(3, first.NextOffset);
        Assert.True(first.HasMore);

        var rest = AppInventoryPayloadPager.CreatePage(apps, first.NextOffset, -1, -1);
        Assert.Equal(JsonSerializer.Serialize(apps[3..], AndroidApiJsonContext.Default.ListAppServiceModel), rest.Json);
        Assert.Equal(apps.Count, rest.NextOffset);
        Assert.False(rest.HasMore);
    }

    // Проверяет, что helper дробит inventory на страницы с монотонным nextOffset.
    [Fact]
    public void CreatePage_returns_all_items_without_duplicates_across_pages()
    {
        var apps = Enumerable.Range(0, 24)
            .Select(index => Model(index, new string('x', 80)))
            .ToArray();
        var packageNames = new List<string>();
        var offset = 0;
        var previousOffset = -1;

        for (var page = 0; page < 100; page++)
        {
            var result = AppInventoryPayloadPager.CreatePage(apps, offset, 10, 900);

            Assert.True(result.JsonUtf8Bytes <= 900 || result.Apps.Count == 1);
            Assert.True(result.Offset > previousOffset);
            Assert.True(result.NextOffset > result.Offset || !result.HasMore);
            packageNames.AddRange(result.Apps.Select(app => app.PackageName));

            if (!result.HasMore) break;

            previousOffset = result.Offset;
            offset = result.NextOffset;
        }

        Assert.Equal(apps.Select(app => app.PackageName), packageNames);
        Assert.Equal(packageNames.Count, packageNames.Distinct(StringComparer.Ordinal).Count());
    }

    // Проверяет, что один слишком крупный элемент всё равно возвращается и сдвигает offset.
    [Fact]
    public void CreatePage_returns_single_oversized_item_when_it_exceeds_limit()
    {
        var apps = new[]
        {
            Model(0, new string('x', 2048))
        };

        var result = AppInventoryPayloadPager.CreatePage(apps, 0, 10, 128);

        Assert.Single(result.Apps);
        Assert.True(result.JsonUtf8Bytes > 128);
        Assert.Equal(1, result.NextOffset);
        Assert.False(result.HasMore);
    }

    // Проверяет пустой список и offset за пределами inventory.
    [Fact]
    public void CreatePage_returns_empty_terminal_page_for_empty_or_out_of_range_offset()
    {
        var empty = AppInventoryPayloadPager.CreatePage([], 0, 10, 512);
        Assert.Empty(empty.Apps);
        Assert.Equal("[]", empty.Json);
        Assert.Equal(2, empty.JsonUtf8Bytes);
        Assert.Equal(0, empty.Offset);
        Assert.Equal(0, empty.NextOffset);
        Assert.False(empty.HasMore);

        var outOfRange = AppInventoryPayloadPager.CreatePage([Model(0, "short")], 10, 10, 512);
        Assert.Empty(outOfRange.Apps);
        Assert.Equal(1, outOfRange.Offset);
        Assert.Equal(1, outOfRange.NextOffset);
        Assert.False(outOfRange.HasMore);
    }

    private static AppServiceModel Model(int index, string labelSuffix)
    {
        return new AppServiceModel
        {
            PackageName = $"org.example.app{index:00}",
            Label = $"Example {index:00} {labelSuffix}",
            SourceDirectory = $"/data/app/org.example.app{index:00}/base.apk",
            SplitApks = [$"/data/app/org.example.app{index:00}/config.arm64.apk"],
            CanLaunch = true,
            IsInstalled = true
        };
    }
}
