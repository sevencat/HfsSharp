using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace HfsSharp;

public sealed record HealthResponse(string Status, string Version);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(HealthResponse))]
[JsonSerializable(typeof(Config.HfsConfig))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(List<JsonElement>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(Http.UploadMeta))]
[JsonSerializable(typeof(Http.UploadOwner))]
[JsonSerializable(typeof(Http.BlockRule))]
[JsonSerializable(typeof(List<Http.BlockRule>))]
[JsonSerializable(typeof(Http.IpRecord))]
[JsonSerializable(typeof(Http.ConnectionInfo))]
public sealed partial class HfsJsonContext : JsonSerializerContext;
