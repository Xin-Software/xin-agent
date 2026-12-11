using System.Text.Json;

namespace Xin.Agent.Core;

public class ApiError(int status, string code) : Exception(code)
{
    public int Status { get; } = status;
}

public sealed record Run(string RunId, string Workflow, string WorkflowVersion, string State, string CreatedAt, [property: System.Text.Json.Serialization.JsonIgnore] string? Result, string? SessionId)
{
    [System.Text.Json.Serialization.JsonPropertyName("result")]
    public object? PublicResult => TypedResult.ValueKind == JsonValueKind.Undefined ? Result : TypedResult;
    [System.Text.Json.Serialization.JsonIgnore]
    public JsonElement TypedResult { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasTypedResult => TypedResult.ValueKind != JsonValueKind.Undefined;
    public string? Reason { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Outcome { get; init; }
}
public sealed record DecisionOption(string Id, string Label);

public sealed record Decision(string InteractionId, string RunId, long Revision, string State, string? Response, string ExpiresAt, string Kind, string Description, string CreatedAt)
{
    [System.Text.Json.Serialization.JsonIgnore] public string? Question { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string[]? Choices { get; init; }
    public string Title => Question ?? Kind switch { "confirm" => "Confirm request", "live-agent" => "Approve service_name tool", "choice" => "Select a mode", "structured" => "Provide an answer", _ => "Enter a response" };
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? ResponseSchema { get; init; }
    public string Authority => Kind is "confirm" or "live-agent" ? "operator" : "owner";
    public string? Operation => Kind == "live-agent" ? "service_name:{}" : null;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DecisionOption[]? OptionDescriptors { get; init; }
    public string[] Options => Choices ?? Kind switch { "confirm" or "live-agent" => ["approve", "reject"], "choice" => ["draft", "review"], _ => [] };
}
public sealed record JournalEvent(string EventId, string RunId, long Sequence, string OccurredAt, string Type, string? ActivityId, string? OccurrenceId, JsonElement Payload)
{
    public int SchemaVersion => 1;
    public string TraceId { get; init; } = RunId;
    public string Durability => "durable";
}

public static class Fields
{
    public static void Object(JsonElement data, params string[] allowed)
    {
        if (data.ValueKind != JsonValueKind.Object)
            throw new ApiError(422, "expected_object");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in data.EnumerateObject())
            if (!allowed.Contains(field.Name) || !seen.Add(field.Name))
                throw new ApiError(422, "unexpected_field");
    }

    public static string Key(string? key) => key is { Length: > 0 and <= 128 } && key.All(c => c is >= '!' and <= '~')
        ? key : throw new ApiError(422, "invalid_idempotency_key");

    public static string? Text(JsonElement data, string name, int max)
    {
        if (!data.TryGetProperty(name, out var field)) return null;
        if (field.ValueKind != JsonValueKind.String || field.GetString() is not { } value || value.Length > max)
            throw new ApiError(422, "invalid_" + name);
        return value;
    }

    public static long Number(JsonElement data, string name, long fallback)
    {
        if (!data.TryGetProperty(name, out var field)) return fallback;
        if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt64(out var value) || value < 0) throw new ApiError(422, "invalid_" + name);
        return value;
    }
}

public sealed record ModelChoice(string Id, string Provider, string Model, string Revision, string[] Workflows);
