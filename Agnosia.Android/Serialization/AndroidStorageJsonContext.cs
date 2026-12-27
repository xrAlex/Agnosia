using System.Text.Json.Serialization;
using Agnosia.Android.Commands;
using Agnosia.Android.Packages;

namespace Agnosia.Android.Serialization;

[JsonSerializable(typeof(CommandProviderAccess))]
[JsonSerializable(typeof(KeyboardAtShutdown))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(IEnumerable<string>))]
internal sealed partial class AndroidStorageJsonContext : JsonSerializerContext;
