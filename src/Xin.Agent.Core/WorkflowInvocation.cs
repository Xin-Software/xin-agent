using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Xin.Agent.Core;

// Contracts use the service's bounded prompt/result wire representation. An object is encoded as JSON.
public sealed record CallValue(
    string Type,
    Dictionary<string, JsonElement>? Properties = null,
    CallValue? Items = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Contract = null
)
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CallValue, ValueSchema> compiled = new();
    private ValueSchema RuntimeSchema => compiled.GetValue(this, c => ValueSchema.Compile(c.Contract
        ?? throw new InvalidDataException("Missing value schema.")));

    internal CallValue Pin(IReadOnlyDictionary<string, JsonElement> definitions)
    {
        if (Contract == null) return this;
        if (Type != "schema" || Properties != null || Items != null) throw new InvalidDataException("Invalid schema contract.");
        return this with { Contract = ValueSchema.Compile(Contract.Value, definitions).Document };
    }

    public bool ObjectParameters() => Type == "object" || Type == "schema" && RuntimeSchema.Type == "object" && !RuntimeSchema.Nullable;

    private static CallValue Field(JsonElement schema) =>
        schema.ValueKind switch
        {
            JsonValueKind.String => new(schema.GetString()!),
            JsonValueKind.Object => schema.Deserialize<CallValue>(WorkflowDesign.Json)
                ?? throw new InvalidDataException("invalid_callable_schema"),
            _ => throw new InvalidDataException("invalid_callable_schema"),
        };

    public void CheckSchema(int depth = 0)
    {
        if (Type == "schema" || Contract != null)
        {
            if (depth != 0 || Type != "schema" || Properties != null || Items != null) throw new InvalidDataException("invalid_callable_schema");
            _ = RuntimeSchema;
            return;
        }
        if (depth > 5)
            throw new InvalidDataException("call_schema_depth");
        if (Type is "string" or "number" or "boolean" && Properties == null && Items == null)
            return;
        if (Type == "array" && Items != null && Properties == null)
        {
            Items.CheckSchema(depth + 1);
            return;
        }
        if (Type != "object" || Properties == null || Properties.Count > 32 || Items != null)
            throw new InvalidDataException("invalid_callable_schema");
        foreach (var (name, schema) in Properties)
        {
            if (!WorkflowDesign.Identifier(name))
                throw new InvalidDataException("invalid_callable_schema");
            Field(schema).CheckSchema(depth + 1);
        }
    }

    public bool Exposes(string path)
    {
        if (Type == "schema")
        {
            ValueSchema? current = RuntimeSchema;
            foreach (var part in path.Split('.')) current = current?.Property(part, false);
            return current != null;
        }
        var field = this;
        foreach (var name in path.Split('.'))
        {
            if (field.Properties == null || !field.Properties.TryGetValue(name, out var nested)) return false;
            field = Field(nested);
        }
        return true;
    }

    public object Schema() =>
        Type switch
        {
            "schema" => RuntimeSchema.Document,
            "object" => new
            {
                type = Type,
                properties = Properties!.ToDictionary(p => p.Key, p => Field(p.Value).Schema()),
                required = Properties!.Keys,
                additionalProperties = false,
            },
            "array" => new
            {
                type = Type,
                items = Items!.Schema(),
                maxItems = 64,
            },
            "string" => new { type = Type, maxLength = 8192 },
            _ => new { type = Type },
        };

    public JsonElement ToolParameters() =>
        JsonSerializer.SerializeToElement(
            ObjectParameters()
                ? Schema()
                : new
                {
                    type = "object",
                    properties = new { input = Schema() },
                    required = new[] { "input" },
                    additionalProperties = false,
                }
        );

    public string ToolInput(JsonElement arguments)
    {
        if (ObjectParameters())
            return arguments.GetRawText();
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty("input", out var arg) || arguments.EnumerateObject().Count() != 1)
            throw new InvalidDataException("expected_single_tool_input");
        return Encode(arg);
    }

    public string Encode(JsonElement arg)
    {
        return Type == "string"
            ? arg.ValueKind == JsonValueKind.String ? arg.GetString()! : throw new InvalidDataException("expected_string_input")
            : arg.GetRawText();
    }

    public object Decode(string value) =>
        Type == "string" ? value : JsonSerializer.Deserialize<JsonElement>(value);

    public void Validate(string value)
    {
        if (value.Length > 8192)
            throw new InvalidDataException("call_value_limit");
        if (Type == "string")
            return;
        using var doc = JsonDocument.Parse(value);
        if (Type == "schema") { RuntimeSchema.Validate(doc.RootElement); return; }
        if (!Accepts(doc.RootElement))
            throw new InvalidDataException("call_contract_mismatch");
    }

    private bool Accepts(JsonElement value)
    {
        switch (Type)
        {
            case "string":
                return value.ValueKind == JsonValueKind.String;
            case "number":
                return value.ValueKind == JsonValueKind.Number;
            case "boolean":
                return value.ValueKind is JsonValueKind.True or JsonValueKind.False;
            case "array":
                return value.ValueKind == JsonValueKind.Array
                    && value.GetArrayLength() <= 64
                    && value.EnumerateArray().All(Items!.Accepts);
            case "object" when value.ValueKind == JsonValueKind.Object:
                var names = new HashSet<string>();
                return value
                        .EnumerateObject()
                        .All(p =>
                            names.Add(p.Name)
                            && Properties!.TryGetValue(p.Name, out var schema)
                            && Field(schema).Accepts(p.Value)
                        )
                    && names.Count == Properties!.Count;
            default:
                return false;
        }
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
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CallValue? Output,
    string[] Grants,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkflowOutcome[]? Outcomes = null
);

public sealed record CallableWorkflow(
    string Name,
    string Workflow,
    string Version,
    string Description,
    CallValue Input,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CallValue? Output,
    string[] Grants,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkflowOutcome[]? Outcomes = null
)
{
    internal ValueSchema OutcomeSchema(string? outcome) => ValueSchema.Compile(Outcomes?.SingleOrDefault(o => o.Id == outcome)?.Schema
        ?? throw new InvalidDataException("Unknown callable terminal outcome."));

    internal void ValidateResult(string? outcome, string value)
    {
        if (Outcomes == null) { Output!.Validate(value); return; }
        if (value.Length > 8192) throw new InvalidDataException("call_value_limit");
        OutcomeSchema(outcome).Validate(JsonSerializer.Deserialize<JsonElement>(value));
    }

    internal object DecodeResult(string? outcome, string value)
    {
        ValidateResult(outcome, value);
        return Outcomes == null ? Output!.Decode(value) : JsonSerializer.Deserialize<JsonElement>(value);
    }

    internal object ModelResult(string? outcome, string value) => Outcomes == null ? DecodeResult(outcome, value) :
        JsonSerializer.SerializeToElement(new { outcome, value = DecodeResult(outcome, value) });

    internal bool CompatibilityOnly { get; init; }
    [JsonIgnore]
    public string Binding => (CompatibilityOnly ? "legacy:" : "workflow:") + Name + "@" + Version;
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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Outcome { get; init; }
}

public interface IWorkflowInvocations
{
    bool HistoricalChild(string parent, string visit);
    bool HasCalls(string parent);
    bool HasUnsettledChildren(string parent);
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
