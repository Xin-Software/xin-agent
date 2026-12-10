using System.Text.Json;

namespace Xin.Agent.Core;

public sealed record BlockDescriptor(
    string Kind,
    string[] Fields,
    string[] Exits,
    string[] Inputs,
    string[] Outputs,
    bool Human = false,
    bool DynamicExits = false,
    ActivityField[]? Configuration = null, int Version = 1, string? GrantType = null, string? GrantId = null, string? NativeType = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] JsonElement? InputSchema = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] JsonElement? OutputSchema = null
)
{
    public static IEnumerable<BlockDescriptor> Available(Catalog catalog) =>
        catalog.Activities.Values;
}

public sealed record ActivityField(string Name, string Type, JsonElement Default, int? Minimum = null, int? Maximum = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ResourceType = null)
{
    public bool Accepts(JsonElement value) => Type switch
    {
        "Int32" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= Minimum && n <= Maximum,
        "Boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "String" => value.ValueKind == JsonValueKind.String && value.GetString()!.Length >= Minimum && value.GetString()!.Length <= Maximum,
        _ => false
    };
}
