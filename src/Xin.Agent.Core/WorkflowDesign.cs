using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Xin.Agent.Core;

public interface IWorkflowResourceValidation
{
    string? Validate(WorkflowRow row);
}

public sealed record WorkflowRoute(string Id, string Label, string? To, string? Value = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string[]? Grants = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ValueBinding? Return = null);

public sealed record WorkflowRow(
    string Id,
    string Title,
    string Kind,
    string Text,
    WorkflowRoute[] Routes,
    string Model = "session.model",
    string[]? Tools = null,
    string? Variable = null,
    string? Op = null,
    string? Operand = null,
    bool History = false,
    Dictionary<string, string>? Schema = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Dictionary<string, JsonElement>? Configuration = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Provider = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxOutputTokens = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ContextBytes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReasoningEffort = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] float? Temperature = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Skills = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, JsonElement>? ProviderOptions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? VariableScope = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool StreamResponse = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ValueBinding? Value = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ValueBinding? Right = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? ResponseSchema = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PinnedToolContract? ToolContract = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? ToolRevisions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, ValueBinding>? InferenceSettings = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, ValueBinding>? BoundArguments = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, Dictionary<string, ValueBinding>>? ToolArguments = null
)
{
    public Dictionary<string, ValueBinding>? ArgumentsFor(string binding) =>
        ToolArguments?.GetValueOrDefault(binding) ?? BoundArguments;

    internal string VariableKey() => (VariableScope == "session" ? "vars.session." : "vars.") + Variable;
}

public sealed record WorkflowDesign(string Id, string Title, string Start, WorkflowRow[] Rows,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CallableContract? Callable = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, JsonElement>? LocalTypes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkflowData? Data = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? TypeDependencies = null)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };
    private static readonly HashSet<string> LegacyKinds = ["Text input", "Choice", "Confirmation", "Condition", "Set variable", "Parallel", "Agent", "Inference"];

    internal static readonly Regex Binding = new(
        @"\{\{([\w-]+)(?:\.([\w.-]+))?\}\}",
        RegexOptions.CultureInvariant
    );

    [System.Text.Json.Serialization.JsonIgnore]
    public WorkflowRow Entry => Rows.First(r => r.Id == Start);

    internal static bool Identifier(string? id) =>
        id is { Length: > 0 and <= 64 }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');



    public static bool Human(string kind) => kind is "Text input" or "Choice" or "Confirmation";

    public static string[] Ports(WorkflowRow row) =>
        row.Kind switch
        {
            "Condition" => ["true", "false"],
            "Confirmation" => ["approve", "reject"],
            "Choice" or "Parallel" => row
                .Routes.Where(r => r.Id != "failed")
                .Select(r => r.Id)
                .ToArray(),
            _ => ["done"],
        };

    internal WorkflowDesign PinTypes(Catalog catalog)
    {
        if (Data == null && LocalTypes == null && Callable?.Input?.Contract == null && Callable?.Output?.Contract == null) return this;
        var types = catalog.Types;
        var definitions = NamedTypes.Definitions(types, LocalTypes);
        var schemas = (LocalTypes?.Values.AsEnumerable() ?? []).Concat(Data?.Variables?.Where(v => v != null).Select(v => v.Schema) ?? [])
            .Concat(Rows.Select(r => r.ResponseSchema).Append(Callable?.Input?.Contract).Append(Callable?.Output?.Contract)
                .Append(Data?.Result).OfType<JsonElement>());
        var pins = NamedTypes.Dependencies(types, schemas).Concat(TypeDependencies ?? []).Distinct().Order(StringComparer.Ordinal).ToArray();
        return this with
        {
            TypeDependencies = pins.Length == 0 ? null : pins,
            Data = Data?.Pin(definitions),
            Rows = Rows.Select(r => r with
            {
                ResponseSchema = r.ResponseSchema is { } schema ? ValueSchema.Compile(schema, definitions).Document : null,
                ToolContract = Data == null ? null : r.ToolContract ?? catalog.PinTool(r),
                ToolRevisions = Data == null || r.Tools is not { Length: > 0 } ? null :
                    r.ToolRevisions ?? r.Tools.Distinct().ToDictionary(key => key, key => catalog.ToolRevision(key) ?? throw new InvalidDataException("Unknown tool revision."))
            }).ToArray(),
            LocalTypes = LocalTypes?.ToDictionary(p => p.Key, p => ValueSchema.Compile(p.Value, definitions).Document),
            Callable = Callable == null ? null : Callable with
            {
                Input = Callable.Input?.Pin(definitions) ?? throw new InvalidDataException("Missing callable input."),
                Output = Callable.Output?.Pin(definitions) ?? throw new InvalidDataException("Missing callable output.")
            }
        };
    }

    public string[] Check(Catalog catalog)
    {
        List<string> errors = [];
        if (
            !Identifier(Id)
            || Title is not { Length: > 0 and <= 256 }
            || Rows is not { Length: > 0 and <= 64 }
        )
            return ["Give the workflow an ID, title and 1–64 blocks."];
        WorkflowDesign pinned;
        try
        {
            pinned = PinTypes(catalog);
            if (Data == null && Rows.Any(r => r.Value != null || r.Right != null || r.ToolContract != null || r.ResponseSchema != null || r.Routes?.Any(e => e.Return != null) == true))
                errors.Add("Typed bindings require workflow data version 2.");
            if (pinned.Data != null && pinned.Callable != null && (pinned.Callable.Output.Contract == null || pinned.Callable.Output.Type != "schema" ||
                !ValueSchema.Compile(pinned.Data.Result).AssignableTo(ValueSchema.Compile(pinned.Callable.Output.Contract!.Value))))
                errors.Add("Typed callable output must accept the workflow result contract.");
            if (pinned.Data != null && pinned.Callable?.Input.Type == "schema" && pinned.Rows.Any(r => r.Id == Start && Human(r.Kind)))
                errors.Add("A typed callable must start with a data activity. Place human questions after its entry.");
            if (pinned.Callable is { } contract)
                catalog.ValidateCallable(new(Id, Id, "draft", contract.Description, contract.Input, contract.Output, contract.Grants));
        }
        catch (InvalidDataException e) { return [e.Message]; }
        var ids = Rows.Select(r => r.Id).ToHashSet();
        if (ids.Count != Rows.Length || !ids.Contains(Start))
            errors.Add("Choose one entry and use unique block IDs.");
        foreach (var row in Rows)
        {
            void Error(string message) => errors.Add($"{row.Id} · {message}");
            if (
                !Identifier(row.Id)
                || Data != null && row.Id == "failure" && Rows.Any(r => r.Routes?.Any(e => e.Id == "failed") == true)
                || row.Id is "input" or "vars" or "root"
                || !catalog.Activities.ContainsKey(row.Kind)
                || string.IsNullOrWhiteSpace(row.Title)
                || row.Text == null
                || row.Routes == null
            )
            {
                Error("Invalid block ID, type, title or configuration.");
                continue;
            }
            if (
                Data == null && row.Id == Start
                && (catalog.Activities[row.Kind].Fields.Contains("model") || Binding.Matches(row.Text).Any(m => !m.Value.StartsWith("{{vars.session.", StringComparison.Ordinal)))
            )
                Error("Entry requires an upstream value.");
            if (catalog.Activities[row.Kind].Fields.Contains("model"))
            {
                if (Data == null && Start != row.Id && !Binding.IsMatch(row.Text))
                    Error("Connect an upstream input in the prompt.");
                if (row.Skills is { Length: > 16 } || row.Skills?.Any(id => !catalog.Resources.Any(r => r.Type == "skill" && r.Id == id)) == true)
                    Error("Unknown skill or too many skills.");
                var dynamicProvider = row.InferenceSettings?.ContainsKey("provider") == true;
                var dynamicModel = row.InferenceSettings?.ContainsKey("model") == true;
                if (row.Provider != null || dynamicProvider)
                {
                    if (!dynamicProvider && row.Provider != null && !Binding.IsMatch(row.Provider))
                    {
                        var resource = catalog.Resources.FirstOrDefault(r => r.Type == "provider" && r.Id == row.Provider);
                        if (resource?.Capabilities == null) Error("Unknown provider connection.");
                        else if (resource.Capabilities is IWorkflowResourceValidation validation && validation.Validate(dynamicModel ? row with { Model = "{{model}}" } : row) is { } message)
                            Error(message);
                    }
                    if (row.ProviderOptions?.Count > 16) Error("Too many provider options.");
                    if (!dynamicModel && (string.IsNullOrWhiteSpace(row.Model) || row.Model == "session.model" || row.Model.Length > 128) || row.MaxOutputTokens is < 1 or > 16384 || row.ContextBytes is < 256 or > ExecutionLimits.MaximumContextBytes || row.Temperature is < 0 or > 2)
                        Error("Invalid model identifier or inference settings.");
                }
                else if (
                    !dynamicModel && !catalog.Models.Any(m =>
                        (row.Model == "session.model" || m.Id == row.Model) && ModelAllowed(m, Id)
                    )
                )
                    Error(catalog.Models.Count == 0 ? "Select a provider connection and enter a model identifier." : "Model profile unavailable.");
            }
            if (row.StreamResponse && (row.Provider == null && row.InferenceSettings?.ContainsKey("provider") != true || row.Kind is not ("Agent" or "Inference")))
                Error("Live responses require a named provider on an Agent or Inference activity.");
            if (row.Kind == "Call workflow" && (row.Tools?.Length != 1 || !catalog.TryCallable(row.Tools[0], out _)))
                Error("Select exactly one callable workflow.");
            if (Data == null && row.Kind == "Call workflow" && row.Tools is [var binding] && catalog.TryCallable(binding, out var callable) && !Binding.IsMatch(row.Text))
            {
                try { callable.Input.Validate(row.Text); }
                catch (Exception e) when (e is InvalidDataException or JsonException) { Error("Literal input does not match the callable contract."); }
            }
            if (row.Kind == "Inference" && row.Tools?.Any(t => !catalog.TryCallable(t, out _)) == true)
                Error("Inference tools must be callable workflows.");
            foreach (var tool in row.Tools ?? [])
                if (!catalog.Activities[row.Kind].Fields.Contains("tools") || !catalog.HasTool(tool))
                    Error($"Unavailable tool {tool}.");
            if (
                row.Kind == "Set variable"
                && (!Identifier(row.Variable) || row.Op is not ("set" or "add"))
            )
                Error("Choose a variable and set or add.");
            if (row.VariableScope != null && (row.Kind != "Set variable" || row.VariableScope is not ("run" or "session")))
                Error("Choose Run or Session scope for a variable assignment.");
            if (row.Kind == "Coalesce")
            {
                var inputs = Binding.Matches(row.Text);
                if (inputs.Any(m => m.Groups[1].Value == "input") || inputs.Select(m => m.Value).Distinct().Count() < 2)
                    Error("Choose at least two distinct named bindings for the combined output. A routed input is ambiguous here.");
            }
            if (row.Kind == "Condition" && row.Op is not ("equals" or "greater" or "atLeast") && (Data == null || row.Op is not ("isNull" or "isNotNull")))
                Error("Choose a comparison.");
            if (
                row.Schema?.Any(p =>
                    !Identifier(p.Key) || p.Value is not ("string" or "number" or "boolean")
                ) == true
            )
                Error("Invalid structured result schema.");
            if (
                row.Kind is "Choice" or "Confirmation"
                && row.Routes.Select(r => r.Label).Distinct().Count() != row.Routes.Length
            )
                Error("Choice labels must be unique.");
            if (Data == null && (row.InferenceSettings != null || row.BoundArguments != null || row.ToolArguments != null)) Error("Inference bindings require typed workflow data.");
            if (Data == null && row.Kind == "Condition" && row.Id == Start)
                Error("Condition requires an upstream value.");
            var extension = catalog.Activities.GetValueOrDefault(row.Kind);
            if (extension != null)
            {
                if (!catalog.Grants(extension)) Error("Required resource grant unavailable.");
                var fields = extension.Configuration ?? [];
                if (fields.Any(f => f.ResourceType == "tool") && catalog.SelectedTool(row) == null)
                    Error("Select an available registered tool.");
                foreach (var (key, value) in row.Configuration ?? [])
                {
                    var field = fields.SingleOrDefault(f => f.Name == key);
                    if (field == null || !field.Accepts(value)) Error($"Invalid configuration: {key}.");
                }
            }
            else if (row.Configuration != null) Error("Unexpected activity configuration.");
            var ports = extension is { DynamicExits: false } ? extension.Exits : Ports(row);
            if (
                ports.Length == 0
                || row.Routes.Length > 32
                || row.Routes.Select(r => r.Id).Distinct().Count() != row.Routes.Length
                || ports.Any(p => !row.Routes.Any(r => r.Id == p))
            )
                Error("Missing or duplicate exits.");
            foreach (var route in row.Routes)
                if (
                    route.Grants is { Length: > 128 } || route.Grants?.Any(g => string.IsNullOrEmpty(g) || g.Length > 192 || !g.Contains('/')) == true
                    || !Identifier(route.Id)
                    || string.IsNullOrWhiteSpace(route.Label)
                    || (!ports.Contains(route.Id) && route.Id != "failed")
                    || (route.To != "$finish" && (route.To == null || !ids.Contains(route.To)))
                )
                    Error($"Connect exit {route.Label}.");
            foreach (
                var template in row.Routes.Select(r => r.Value).Append(row.Text).Append(row.Operand).Append(row.Provider).Append(row.Model).Append(row.ReasoningEffort)
            )
                foreach (Match match in Binding.Matches(template ?? ""))
                    if (
                        match.Groups[1].Value is not ("input" or "vars")
                        && !ids.Contains(match.Groups[1].Value)
                    )
                        Error($"Unknown input {match.Value}.");
        }
        if (errors.Count == 0)
        {
            HashSet<string> reachable = [];
            Stack<string> todo = new();
            todo.Push(Start);
            while (todo.TryPop(out var id))
                if (reachable.Add(id))
                    foreach (var edge in Rows.Single(r => r.Id == id).Routes)
                        if (edge.To != "$finish")
                            todo.Push(edge.To!);
            foreach (var row in Rows.Where(r => !reachable.Contains(r.Id)))
                errors.Add($"{row.Id} · Unreachable block.");
        }
        if (errors.Count == 0)
            errors.AddRange(WorkflowConnections.Validate(pinned, catalog));
        return errors.ToArray();
    }

    internal static bool ModelAllowed(ModelChoice m, string id) =>
        m.Workflows.Contains(id)
        || (m.Id is "default" or "review" && m.Workflows.Contains("agent"));

    internal string Native(Catalog catalog, bool historicalLiteralTypes = false)
    {
        var pinned = PinTypes(catalog);
        var activities = pinned.Rows.Select(row =>
        {
            var descriptor = catalog.Activities[row.Kind];
            var projected = row with
            {
                Routes = row.Routes.Select(r => r with { To = r.To == "$finish" ? "$finish" : null }).ToArray()
            };
            var node = JsonSerializer.SerializeToNode(new
            {
                id = row.Id,
                type = descriptor.NativeType,
                version = descriptor.Version,
                settings = new
                {
                    typeName = "String",
                    expression = new { type = "Literal", value = JsonSerializer.Serialize(projected, Json) }
                }
            }, Json)!.AsObject();
            foreach (var field in descriptor?.Configuration ?? [])
                node[field.Name] = Literal(historicalLiteralTypes ? "Int32" : field.Type, row.Configuration?.GetValueOrDefault(field.Name, field.Default) ?? field.Default);
            return node;
        });
        var connections = Rows.SelectMany(row =>
            row.Routes.Where(r => r.To != "$finish")
                .Select(r => new
                {
                    source = new { activity = row.Id, port = r.Id },
                    target = new { activity = r.To, port = "In" },
                })
        );
        var body = JsonSerializer.Serialize(
            new
            {
                definitionId = Id,
                name = Title,
                version = 1,
                root = new
                {
                    id = "root",
                    type = "Elsa.Flowchart",
                    version = 1,
                    start = Start,
                    activities,
                    connections,
                },
            },
            Json
        );
        if (Callable == null && LocalTypes == null && Data == null) return body;
        var native = JsonNode.Parse(body)!.AsObject();
        var custom = new JsonObject();
        if (Callable != null) custom["xinCallable"] = JsonSerializer.SerializeToNode(pinned.Callable, Json);
        if (LocalTypes != null) custom["xinLocalTypes"] = JsonSerializer.SerializeToNode(pinned.LocalTypes, Json);
        if (Data != null) custom["xinData"] = JsonSerializer.SerializeToNode(pinned.Data, Json);
        if (pinned.TypeDependencies != null) custom["xinTypeDependencies"] = JsonSerializer.SerializeToNode(pinned.TypeDependencies);
        native["customProperties"] = custom;
        return native.ToJsonString(Json);
    }

    internal static CallableContract? ReadContract(JsonElement def)
    {
        if (!def.TryGetProperty("customProperties", out var properties)) return null;
        Fields.Object(properties, "xinCallable", "xinLocalTypes", "xinData", "xinTypeDependencies");
        if (!properties.TryGetProperty("xinCallable", out _)) return null;
        return properties.GetProperty("xinCallable").Deserialize<CallableContract>(Json) ?? throw new InvalidDataException("invalid_callable");
    }

    private static JsonNode Literal(string typeName, JsonElement value) => JsonSerializer.SerializeToNode(new
    {
        typeName,
        expression = new { type = "Literal", value }
    })!;

    internal static WorkflowDesign Read(JsonElement def, Catalog catalog)
    {
        var root = def.GetProperty("root");
        Fields.Object(def, "definitionId", "name", "version", "root", "customProperties");
        Fields.Object(root, "id", "type", "version", "start", "activities", "connections");
        if (Fields.Number(root, "version", 1) != 1 || root.GetProperty("id").GetString() != "root")
            throw new InvalidDataException("Unsupported flowchart root.");
        var connections = root.GetProperty("connections").EnumerateArray().ToArray();
        var used = new HashSet<(string, string)>();
        foreach (var edge in connections)
        {
            Fields.Object(edge, "source", "target");
            var src = edge.GetProperty("source");
            var dest = edge.GetProperty("target");
            Fields.Object(src, "activity", "port");
            Fields.Object(dest, "activity", "port");
            if (
                dest.GetProperty("port").GetString() != "In"
                || !used.Add(
                    (src.GetProperty("activity").GetString()!, src.GetProperty("port").GetString()!)
                )
            )
                throw new InvalidDataException("Invalid or duplicate connection.");
        }
        var rows = root.GetProperty("activities")
            .EnumerateArray()
            .Select(activity =>
            {
                var type = activity.GetProperty("type").GetString()!;
                var descriptor = catalog.ActivityTypes.GetValueOrDefault(type);
                Fields.Object(activity, ["id", "type", "version", "settings", .. (descriptor?.Configuration ?? []).Select(f => f.Name)]);
                var settings = activity.GetProperty("settings");
                Fields.Object(settings, "typeName", "expression");
                Fields.Object(settings.GetProperty("expression"), "type", "value");
                if (
                    Fields.Number(activity, "version", 1) != (descriptor?.Version ?? 1)
                    || settings.GetProperty("typeName").GetString() != "String"
                )
                    throw new InvalidDataException("Unsupported block settings.");
                if (type != "Xin.WorkflowBlock" && descriptor == null)
                    throw new InvalidDataException("Unsupported graph activity.");
                var expr = activity.GetProperty("settings").GetProperty("expression");
                if (expr.GetProperty("type").GetString() != "Literal")
                    throw new InvalidDataException("Expected literal block settings.");
                var row = JsonSerializer.Deserialize<WorkflowRow>(
                    expr.GetProperty("value").GetString()!,
                    Json
                )!;
                if (type == "Xin.WorkflowBlock" ? !LegacyKinds.Contains(row.Kind) : descriptor?.Kind != row.Kind)
                    throw new InvalidDataException("Activity type mismatch.");
                foreach (var field in descriptor?.Configuration ?? [])
                {
                    var value = row.Configuration?.GetValueOrDefault(field.Name, field.Default) ?? field.Default;
                    var stored = JsonNode.Parse(activity.GetProperty(field.Name).GetRawText());
                    // First-generation module publications tagged every typed literal as Int32.
                    if (!JsonNode.DeepEquals(stored, Literal(field.Type, value)) && !JsonNode.DeepEquals(stored, Literal("Int32", value)))
                        throw new InvalidDataException("Activity configuration mismatch.");
                }
                if (row.Id != activity.GetProperty("id").GetString())
                    throw new InvalidDataException("Block ID mismatch.");
                return row with
                {
                    Routes = row
                        .Routes.Select(r =>
                        {
                            var matches = connections
                                .Where(c =>
                                    c.GetProperty("source").GetProperty("activity").GetString()
                                        == row.Id
                                    && c.GetProperty("source").GetProperty("port").GetString()
                                        == r.Id
                                )
                                .ToArray();
                            if (
                                matches.Length != 0 && r.To != null
                                || matches.Length == 0 && r.To != "$finish"
                            )
                                throw new InvalidDataException(
                                    "Exit does not match its connection."
                                );
                            used.Remove((row.Id, r.Id));
                            return matches.Length == 0
                                ? r
                                : r with
                                {
                                    To = matches
                                        .Single()
                                        .GetProperty("target")
                                        .GetProperty("activity")
                                        .GetString(),
                                };
                        })
                        .ToArray(),
                };
            })
            .ToArray();
        var graph = new WorkflowDesign(
            def.GetProperty("definitionId").GetString()!,
            def.GetProperty("name").GetString()!,
            root.GetProperty("start").GetString()!,
            rows, ReadContract(def), def.TryGetProperty("customProperties", out var custom) && custom.TryGetProperty("xinLocalTypes", out var types)
                ? types.Deserialize<Dictionary<string, JsonElement>>(Json) : null,
            custom.ValueKind == JsonValueKind.Object && custom.TryGetProperty("xinData", out var data) ? data.Deserialize<WorkflowData>(Json) : null,
            custom.ValueKind == JsonValueKind.Object && custom.TryGetProperty("xinTypeDependencies", out var deps) ? deps.Deserialize<string[]>() : null
        );
        // Only drafts may depend on a mutable catalogue alias. Imported native definitions
        // already have a content hash, so all their schemas must be self-contained.
        foreach (var schema in graph.LocalTypes?.Values ?? Enumerable.Empty<JsonElement>()) ValueSchema.Compile(schema);
        if (graph.Data != null)
        {
            graph.Data.Pin(new Dictionary<string, JsonElement>());
            foreach (var row in rows)
            {
                if (row.ResponseSchema is { } response) ValueSchema.Compile(response);
                if (row.Tools is { Length: > 0 } && row.ToolRevisions == null) throw new InvalidDataException("Missing tool revisions.");
                if (catalog.SelectedTool(row) != null && row.ToolContract == null)
                    throw new InvalidDataException("Typed tool invocation needs a pinned contract.");
            }
        }
        if (used.Count != 0)
            throw new InvalidDataException("Connection refers to an unknown exit.");
        return graph;
    }
}
