using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Azmcp.Server.Models;

[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(ResourceGroupCreateResult))]
[JsonSerializable(typeof(IsolateResult))]
[JsonSerializable(typeof(IsolationCandidate))]
[JsonSerializable(typeof(IsolationPreviewPlan))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(ToolErrorResult))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
public sealed partial class AzmcpJsonContext : JsonSerializerContext;
