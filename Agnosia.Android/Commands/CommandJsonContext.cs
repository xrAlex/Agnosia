using System.Text.Json.Serialization;
using Agnosia.Android.Commands.Handlers;
using Agnosia.Android.Api.Platform;
using Agnosia.Models;

namespace Agnosia.Android.Commands;

[JsonSerializable(typeof(ProfilePingPayload))]
[JsonSerializable(typeof(QueryLogsPayload))]
[JsonSerializable(typeof(QueryPermissionsPayload))]
[JsonSerializable(typeof(SynchronizePreferenceRequest))]
[JsonSerializable(typeof(QueryAppsRequest))]
[JsonSerializable(typeof(QueryAppsResponse))]
[JsonSerializable(typeof(QueryWidgetAppsRequest))]
[JsonSerializable(typeof(QueryWidgetAppsResponse))]
[JsonSerializable(typeof(FreezeIsolatedAppsResult))]
[JsonSerializable(typeof(QueryAppIconRequest))]
[JsonSerializable(typeof(QueryAppIconResponse))]
[JsonSerializable(typeof(QueryAppIconsRequest))]
[JsonSerializable(typeof(QueryAppIconsResponse))]
[JsonSerializable(typeof(ProviderLogPageRequest))]
[JsonSerializable(typeof(ProviderLogPageResponse))]
[JsonSerializable(typeof(PackageStateQuery))]
[JsonSerializable(typeof(PackageStateResult))]
[JsonSerializable(typeof(AppPermissionsRequest))]
[JsonSerializable(typeof(AppRiskRequest))]
[JsonSerializable(typeof(AppServiceModel))]
[JsonSerializable(typeof(IReadOnlyList<AppPermissionSnapshot>))]
[JsonSerializable(typeof(AppPermissionSnapshot[]))]
[JsonSerializable(typeof(SetPackageHiddenRequest))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
// Legacy Activity responses carry a mix of scalar extra values, packages and icon bundles.
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(Dictionary<string, byte[]?>))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
internal sealed partial class CommandJsonContext : JsonSerializerContext;
