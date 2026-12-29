using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Agnosia.Android.Commands;
using Agnosia.Android.Commands.Handlers;
using Agnosia.Android.Packages;
using Agnosia.Android.Serialization;
using Agnosia.Android.Widgets;
using Agnosia.Models;
using Xunit;

namespace Agnosia.Unit.Android.Commands;

public sealed class CommandJsonContextTests
{
    [Fact]
    public void GeneratedMetadata_MatchesReflectionForCommandContracts()
    {
        var context = CommandJsonContext.Default;
        Check(new ProfilePingPayload(true, false, 42, null), context.ProfilePingPayload);
        Check(new QueryLogsPayload("[]"), context.QueryLogsPayload);
        Check(new QueryPermissionsPayload(true, false, true), context.QueryPermissionsPayload);
        Check(new SynchronizePreferenceRequest("preference", true), context.SynchronizePreferenceRequest);
        Check(["com.example", "org.example"], context.StringArray);
        Check("com.example/.Keyboard", context.String);
        Check(new QueryAppsRequest(true, null, 3, 10, 200, ["com.example"]), context.QueryAppsRequest);
        Check(new QueryAppsResponse("[]", ["com.example"], 4, true, 10), context.QueryAppsResponse);
        Check(new QueryAppIconRequest(null), context.QueryAppIconRequest);
        Check(new QueryAppIconResponse([0, 1, 254, 255]), context.QueryAppIconResponse);
        Check(new QueryAppIconResponse([0, 1, 254, 255], 4_294_967_301), context.QueryAppIconResponse);
        Check(new QueryAppIconsRequest(["com.example"]), context.QueryAppIconsRequest);
        Check(new QueryAppIconsRequest(["com.example"], WidgetSize: true), context.QueryAppIconsRequest);
        Check(WidgetApp.IconRequest([new WidgetApp("com.example", "Example", WidgetStatus.Frozen, VersionCode: 4_294_967_301)]),
            context.QueryAppIconsRequest);
        Check(new QueryAppIconsResponse(new Dictionary<string, byte[]?>
        {
            ["com.example"] = [1, 2, 3], ["missing"] = null
        }), context.QueryAppIconsResponse);
        Check(new QueryAppIconsResponse(new Dictionary<string, byte[]?> { ["com.example"] = [1, 2, 3] },
            new Dictionary<string, long> { ["com.example"] = 4_294_967_301 }), context.QueryAppIconsResponse);
        Check(new ProviderLogPageRequest("token", 12), context.ProviderLogPageRequest);
        Check(new ProviderLogPageResponse("[]", 8, true), context.ProviderLogPageResponse);
        Check(new PackageStateQuery("com.example"), context.PackageStateQuery);
        Check(new PackageStateResult("com.example", true, false), context.PackageStateResult);
        Check(new AppPermissionsRequest("com.example"), context.AppPermissionsRequest);
        Check(new AppRiskRequest("com.example", true), context.AppRiskRequest);
        AppPermissionSnapshot[] permissions =
        [
            new("permission", "label", null, AppPermissionKind.Runtime,
                AppPermissionState.Granted, true, null)
        ];
        Check(permissions, context.AppPermissionSnapshotArray);
        Check<IReadOnlyList<AppPermissionSnapshot>>(permissions, context.IReadOnlyListAppPermissionSnapshot);
        Check(new SetPackageHiddenRequest("com.example"), context.SetPackageHiddenRequest);
        Check(new SetPackageHiddenRequest("com.example", AfterInstall: true), context.SetPackageHiddenRequest);
    }

    [Fact]
    public void Widget_metadata_preserves_typed_requests_outcomes_and_persisted_selections()
    {
        var commands = CommandJsonContext.Default;
        Check(new QueryWidgetAppsRequest("page", 0, null, ["com.example"]), commands.QueryWidgetAppsRequest);
        Check(new QueryWidgetAppsResponse([new("com.example", "Тест", 1L << 35, false, true, true, true, "launch")],
            1, false, "revision"), commands.QueryWidgetAppsResponse);
        Check(new PackageStateResult("com.example", true, false, "launch", false, true, true, true),
            commands.PackageStateResult);
        Check(new FreezeIsolatedAppsResult(2, 1, [new("a", "first", true), new("b", "second", false)]),
            commands.FreezeIsolatedAppsResult);

        var storage = AndroidStorageJsonContext.Default;
        Check(WidgetSettings.Default with { Order = WidgetOrder.Manual, Packages = ["b", "a"] },
            storage.WidgetSettings);
        Check(new WidgetSnapshot(12, [new("a", "Тест", WidgetStatus.Pending, "launch", 5)], true),
            storage.WidgetSnapshot);
        var legacy = JsonSerializer.Deserialize("""{"ProfileSerial":12,"Apps":[]}""", storage.WidgetSnapshot);
        Assert.NotNull(legacy);
        Assert.False(legacy.Complete);
    }

    [Fact]
    public void StorageMetadata_ReadsExistingRecordsAndPreservesOrdinalPackageOrder()
    {
        var context = AndroidStorageJsonContext.Default;
        Check(new CommandProviderAccess(10, 123, "generation"), context.CommandProviderAccess);
        Check(new KeyboardAtShutdown("pkg/.Keyboard", 5, null), context.KeyboardAtShutdown);
        var packages = new[] { "org.test", "com.app", "Org.test" };
        var json = JsonSerializer.Serialize(packages.Order(StringComparer.Ordinal), context.IEnumerableString);
        Assert.Equal("""["Org.test","com.app","org.test"]""", json);
        Assert.Equal(packages.Order(StringComparer.Ordinal), JsonSerializer.Deserialize(json, context.StringArray));
    }

    [Fact]
    public void GeneratedMetadata_SerializesEveryLegacyActivityExtraType()
    {
        var extras = new Dictionary<string, object?>
        {
            ["message"] = "Готово",
            ["error"] = null,
            ["ok"] = true,
            ["offset"] = 5,
            ["version"] = 1L << 36,
            ["packages"] = new[] { "com.example" },
            ["icons"] = new Dictionary<string, byte[]?> { ["com.example"] = [1, 2], ["missing"] = null }
        };
        Assert.Equal(JsonSerializer.Serialize(extras),
            JsonSerializer.Serialize(extras, CommandJsonContext.Default.DictionaryStringObject));
    }

    [Fact]
    public void GeneratedMetadata_UsesLegacyNamesAndDefaults()
    {
        var context = CommandJsonContext.Default;
        var request = JsonSerializer.Deserialize("""{"package":"correct","PackageName":"ignored","future":true}""",
            context.SetPackageHiddenRequest);
        Assert.Equal("correct", request?.PackageName);
        Assert.Equal("""{"package":"correct"}""", JsonSerializer.Serialize(request!, context.SetPackageHiddenRequest));

        var query = JsonSerializer.Deserialize("""{"PackageName":"com.example"}""", context.PackageStateQuery);
        Assert.Null(query?.ConfirmedRecoveryLaunchId);
        var icon = JsonSerializer.Deserialize("""{"icon_png":"AAH+/w=="}""", context.QueryAppIconResponse);
        Assert.Equal(new byte[] { 0, 1, 254, 255 }, icon?.IconPng);
        Assert.Null(JsonSerializer.Deserialize("""{"Icon_Png":"AA=="}""", context.QueryAppIconResponse)?.IconPng);
    }

    private static void Check<T>(T value, JsonTypeInfo<T> metadata)
    {
        // The old transport used the default reflection serializer.
        var legacy = JsonSerializer.Serialize(value);
        Assert.Equal(legacy, JsonSerializer.Serialize(value, metadata));

        var document = JsonNode.Parse(legacy)!;
        if (document is JsonObject obj)
        {
            obj["unknownFutureField"] = 42;
            var withUnknown = obj.ToJsonString();
            var restored = JsonSerializer.Deserialize(withUnknown, metadata);
            Assert.Equal(JsonSerializer.Serialize(JsonSerializer.Deserialize<T>(withUnknown)),
                JsonSerializer.Serialize<T>(restored!, metadata));
        }
        else
        {
            var restored = JsonSerializer.Deserialize(legacy, metadata);
            Assert.Equal(legacy, JsonSerializer.Serialize<T>(restored!, metadata));
        }
    }
}
