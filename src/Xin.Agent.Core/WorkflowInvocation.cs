using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Xin.Agent.Core;

// Callable transport carries ordinary JSON values validated by the shared schema compiler.
public sealed record CallValue(string Type, Dictionary<string, JsonElement>? Properties = null, CallValue? Items = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Contract = null)
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CallValue, ValueSchema> compiled = new();
    private ValueSchema RuntimeSchema => compiled.GetValue(this, c => ValueSchema.Compile(c.SchemaDocument()));

    // Tool manifests may describe the supported JSON schema directly. All validation
    // still uses ValueSchema; callable workflow boundaries require the schema wrapper.
    private JsonElement SchemaDocument()
    {
        if (Type == "schema") return Contract ?? throw new InvalidDataException("Missing value schema.");
        if (Contract != null) throw new InvalidDataException("Unexpected schema wrapper.");
        if (Type == "object" && Properties != null && Items == null)
            return JsonSerializer.SerializeToElement(new
            {
                type = Type,
                properties = Properties.ToDictionary(p => p.Key, p => p.Value.ValueKind == JsonValueKind.String
                    ? JsonSerializer.SerializeToElement(new { type = p.Value.GetString() }) : p.Value),
                required = Properties.Keys,
                additionalProperties = false
            });
        if (Type == "array" && Items != null && Properties == null)
            return JsonSerializer.SerializeToElement(new { type = Type, items = Items.Schema(), maxItems = 64 });
        if (Properties != null || Items != null) throw new InvalidDataException("Invalid value schema.");
        return Type == "string" ? JsonSerializer.SerializeToElement(new { type = Type, maxLength = 8192 }) : JsonSerializer.SerializeToElement(new { type = Type });
    }
    internal CallValue Pin(IReadOnlyDictionary<string, JsonElement> definitions) =>
        new("schema", Contract: ValueSchema.Compile(SchemaDocument(), definitions).Document);
    public bool ObjectParameters() => RuntimeSchema.Type == "object" && !RuntimeSchema.Nullable;
    public void CheckSchema() => _ = RuntimeSchema;
    public bool Exposes(string path)
    {
        ValueSchema? current = RuntimeSchema;
        foreach (var part in path.Split('.')) current = current?.Property(part, false);
        return current != null;
    }
    public object Schema() => RuntimeSchema.Document;
    public JsonElement ToolParameters() => JsonSerializer.SerializeToElement<object>(ObjectParameters() ? RuntimeSchema.ProviderSchema() : new
    {
        type = "object",
        properties = new { input = RuntimeSchema.ProviderSchema() },
        required = new[] { "input" },
        additionalProperties = false
    });
    public string ToolInput(JsonElement arguments)
    {
        if (ObjectParameters()) return arguments.GetRawText();
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty("input", out var arg) || arguments.EnumerateObject().Count() != 1)
            throw ValueSchema.Error("arguments", "Expected exactly one input property.");
        return Encode(arg);
    }
    public string Encode(JsonElement value) => value.GetRawText();
    public object Decode(string value) => JsonSerializer.Deserialize<JsonElement>(value);
    public void Validate(string value)
    {
        if (value.Length > (RuntimeSchema.ContainsContext ? RuntimeSchema.MaximumBytes : 8192)) throw new InvalidDataException("call_value_limit");
        using var document = JsonDocument.Parse(value);
        RuntimeSchema.Validate(document.RootElement);
    }
}

public sealed record WorkflowOutcome(string Id, string Label, JsonElement Schema)
{
    internal static WorkflowOutcome[] Pin(WorkflowOutcome[] outcomes, IReadOnlyDictionary<string, JsonElement> definitions)
    {
        if (outcomes.Length is < 1 or > 16 || outcomes.Any(o => o == null || !WorkflowDesign.Identifier(o.Id) || string.IsNullOrWhiteSpace(o.Label) || o.Label.Length > 256) ||
            outcomes.Select(o => o.Id).Distinct().Count() != outcomes.Length)
            throw new InvalidDataException("Declare 1–16 unique terminal outcomes with stable IDs and labels.");
        return outcomes.Select(o => o with { Schema = ValueSchema.Compile(o.Schema, definitions).Document }).ToArray();
    }

    public static string PortId(string assignment, string outcome) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { assignment, outcome })));
}

public sealed record CallableContract(
    string Description,
    CallValue Input,
    string[] Grants,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkflowOutcome[]? Outcomes = null
);

public sealed record CallableWorkflow(
    string Name,
    string Workflow,
    string Version,
    string Description,
    CallValue Input,
    string[] Grants,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkflowOutcome[]? Outcomes = null
)
{
    internal ValueSchema OutcomeSchema(string? outcome) => ValueSchema.Compile(Outcomes?.SingleOrDefault(o => o.Id == outcome)?.Schema
        ?? throw new InvalidDataException("Unknown callable terminal outcome."));

    internal void ValidateResult(string? outcome, string value)
    {
        if (value.Length > (OutcomeSchema(outcome).ContainsContext ? OutcomeSchema(outcome).MaximumBytes : 8192)) throw new InvalidDataException("call_value_limit");
        OutcomeSchema(outcome).Validate(JsonSerializer.Deserialize<JsonElement>(value));
    }

    internal object DecodeResult(string? outcome, string value)
    {
        ValidateResult(outcome, value);
        return JsonSerializer.Deserialize<JsonElement>(value);
    }

    internal object ModelResult(string? outcome, string value) =>
        JsonSerializer.SerializeToElement(new { outcome, value = DecodeResult(outcome, value) });

    [JsonIgnore]
    public string Binding => "workflow:" + Name + "@" + Version;
    internal string Revision =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));

    public static void Load(Catalog catalog, string? path)
    {
        if (path == null)
            return;
        var entries = JsonSerializer.Deserialize<CallableWorkflow[]>(
            Skills.ReadFile(path, 65536),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            }
        );
        if (entries == null || entries.Length > 128)
            throw new InvalidDataException("invalid_callable_catalog");
        foreach (var item in entries)
            catalog.RegisterCallable(item);
    }
}

public sealed record InvocationLimits(
    int Depth = 4,
    int Total = 32,
    int Outstanding = 8,
    int Batch = 8
)
{
    public static InvocationLimits Load(string path)
    {
        var limits =
            JsonSerializer.Deserialize<InvocationLimits>(
                Skills.ReadFile(path, 4096),
                WorkflowDesign.Json
            ) ?? throw new InvalidDataException("missing_call_limits");
        return Validate(limits);
    }

    public static InvocationLimits Validate(InvocationLimits limits)
    {
        if (
            limits.Depth is < 1 or > 16
            || limits.Total is < 1 or > 256
            || limits.Outstanding < 1
            || limits.Outstanding > limits.Total
            || limits.Batch < 1
            || limits.Batch > Math.Min(limits.Outstanding, 32)
        )
            throw new InvalidDataException("invalid_call_limits");
        return limits;
    }
}

public sealed record WorkflowCall(string Key, string Binding, string Input)
{
    public static string WaitId(string parent, string occurrence, int round = 0) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { parent, occurrence, round })))[..32];
}

public sealed record InvocationOrigin(
    string Root,
    string? Parent = null,
    string? Visit = null,
    int Depth = 0,
    string? Span = null
);

public sealed record Invocation(
    string Parent,
    string Root,
    string Child,
    string Visit,
    string Key,
    string Binding,
    string State,
    string? Output
)
{
    [JsonIgnore]
    public bool InvalidOutput { get; init; }
    internal OperationalValue<JsonElement>? Operational { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Outcome { get; init; }
}

public interface IWorkflowInvocations
{
    bool HasCalls(string parent);
    bool HasUnsettledChildren(string parent);
    bool HasUnsettledChildren(string parent, string visit);
    bool IsChild(string run);
    IReadOnlyList<Invocation> BeginCalls(
        string parent,
        string visit,
        string bookmark,
        IReadOnlyList<WorkflowCall> calls,
        bool tools = false
    );
    IReadOnlyList<Invocation> Consume(string parent, string visit);
    bool Waiting(string parent, string visit);
    bool MatchesBookmark(string parent, string visit, string bookmark);
    bool Ready(string parent, string visit);
}
