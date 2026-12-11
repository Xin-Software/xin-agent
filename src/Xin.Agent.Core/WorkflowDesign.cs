using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Xin.Agent.Core;

public interface IWorkflowResourceValidation
{
    string? Validate(WorkflowRow row);
}

// A literal output belongs to its stable execution outcome, never its display label.
public sealed record WorkflowPortValue(JsonElement Schema, JsonElement Value);

public sealed record WorkflowRoute(string Id, string Label, string? To,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string[]? Grants = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkflowPortValue? Output = null);

public sealed record ContextWorkflowAssignment(string Binding, string Outcome, string? Revision = null);

public sealed record WorkflowRow(
    string Id,
    string Title,
    string Kind,
    string Text,
    WorkflowRoute[] Routes,
    string Model = "default",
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
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, Dictionary<string, ValueBinding>>? ToolArguments = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Outcome = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? ToolAssignmentIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? CancellationSources = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RepeatOutcome = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ValueBinding? RecoveryInput = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ContextWorkflowAssignment? ContextWorkflow = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Instructions = null
)
{
    [JsonIgnore] public bool IsAi => Kind is "Managed Agent" or "Managed Inference" or "Custom Agent" or "Custom Inference" or "Intelligent Dispatch";
    [JsonIgnore] public bool IsCustomAi => Kind is "Custom Agent" or "Custom Inference";
    public Dictionary<string, ValueBinding>? ArgumentsFor(string binding) =>
        ToolArguments?.GetValueOrDefault(binding);

    // Configuration discovery for conservative publication analysis. Runtime selection remains lazy.
    internal IEnumerable<ValueBinding> Bindings()
    {
        if (Value != null) yield return Value;
        else if (WorkflowDesign.Human(Kind)) yield return new("template", JsonSerializer.SerializeToElement(Text));
        if (Right != null) yield return Right;
        if (RecoveryInput != null) yield return RecoveryInput;
        foreach (var binding in InferenceSettings?.Values ?? Enumerable.Empty<ValueBinding>()) yield return binding;
        foreach (var arguments in ToolArguments?.Values ?? Enumerable.Empty<Dictionary<string, ValueBinding>>())
            foreach (var binding in arguments.Values) yield return binding;
    }

    internal string VariableKey() => (VariableScope == "session" ? "vars.session." : "vars.") + Variable;
}

public sealed record WorkflowDesign(string Id, string Title, string Start, WorkflowRow[] Rows,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CallableContract? Callable = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, JsonElement>? LocalTypes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkflowData? Data = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? TypeDependencies = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Scheduling = null)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };

    internal static readonly Regex Binding = new(
        @"\{\{([\w-]+)(?:\.([\w.-]+))?\}\}",
        RegexOptions.CultureInvariant
    );

    [System.Text.Json.Serialization.JsonIgnore]
    public WorkflowRow Entry => Rows.First(r => r.Id == Start);

    internal static bool Identifier(string? id) =>
        id is { Length: > 0 and <= 64 }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');



    [JsonIgnore]
    public bool UsesExplicitScheduling => Scheduling == "explicit";

    [JsonIgnore]
    public bool HasExplicitBoundary => Rows.Any(r => r.Kind is "Workflow Input" or "Return");

    public static bool Human(string kind) => kind is "Text input" or "Choice" or "Confirmation";

    public static string[] Ports(WorkflowRow row) =>
        row.Kind switch
        {
            "Condition" => ["true", "false"],
            "Confirmation" => ["approve", "reject"],
            "Choice" or "Parallel" or "Race" => row
                .Routes.Where(r => r.Id is not ("failed" or "operational"))
                .Select(r => r.Id)
                .ToArray(),
            _ => ["done"],
        };

    internal WorkflowDesign PinTypes(Catalog catalog)
    {
        if (Data == null && LocalTypes == null && Callable?.Input?.Contract == null) return this;
        var types = catalog.Types;
        var definitions = NamedTypes.Definitions(types, LocalTypes);
        var schemas = (LocalTypes?.Values.AsEnumerable() ?? []).Concat(Data?.Variables?.Where(v => v != null).Select(v => v.Schema) ?? [])
            .Concat(Rows.Select(r => r.ResponseSchema).Append(Callable?.Input?.Contract)
                .OfType<JsonElement>())
            .Concat(Callable?.Outcomes?.Where(o => o != null).Select(o => o.Schema) ?? [])
            .Concat(Rows.SelectMany(r => r.Routes ?? []).Where(e => e.Output != null).Select(e => e.Output!.Schema));
        var pins = NamedTypes.Dependencies(types, schemas.Where(s => s.ValueKind != JsonValueKind.Undefined)).Concat(TypeDependencies ?? []).Distinct().Order(StringComparer.Ordinal).ToArray();
        return this with
        {
            TypeDependencies = pins.Length == 0 ? null : pins,
            Data = Data?.Pin(definitions),
            Rows = Rows.Select(r => r with
            {
                Routes = r.Routes.Select(e => e with { Output = e.Output is { } port ? port with { Schema = ValueSchema.Compile(port.Schema, definitions).Document } : null }).ToArray(),
                ResponseSchema = r.ResponseSchema is { } schema ? ValueSchema.Compile(schema, definitions).Document : null,
                ContextWorkflow = r.ContextWorkflow is { } manager ? manager with { Revision = manager.Revision ?? catalog.ToolRevision(manager.Binding) } : null,
                ToolContract = Data == null ? null : r.ToolContract ?? catalog.PinTool(r),
                ToolRevisions = Data == null || r.Tools is not { Length: > 0 } ? null :
                    r.ToolRevisions ?? r.Tools.Distinct().ToDictionary(key => key, key => catalog.ToolRevision(key) ?? throw new InvalidDataException("Unknown tool revision."))
            }).ToArray(),
            LocalTypes = LocalTypes?.ToDictionary(p => p.Key, p => ValueSchema.Compile(p.Value, definitions).Document),
            Callable = Callable == null ? null : Callable with
            {
                Input = Callable.Input?.Pin(definitions) ?? throw new InvalidDataException("Missing callable input."),
                Outcomes = Callable.Outcomes == null ? null : WorkflowOutcome.Pin(Callable.Outcomes, definitions)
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
            || Rows.Any(r => r == null || r.Routes == null || r.Routes.Any(e => e == null))
        )
            return ["Give the workflow an ID, title and 1–64 blocks."];
        if (Data?.Version != 2 || Scheduling != "explicit" || Callable?.Input.Type != "schema" || Callable.Outcomes == null)
            return ["Workflows require typed data version 2, explicit scheduling, a schema input and named terminal outcomes. Recreate obsolete development definitions."];
        WorkflowDesign pinned;
        try
        {
            pinned = PinTypes(catalog);
            if (pinned.Data != null && pinned.Callable?.Input.Type == "schema" && pinned.Rows.Any(r => r.Id == Start && Human(r.Kind)))
                errors.Add("A typed callable must start with a data activity. Place human questions after its entry.");
            if (pinned.Callable is { } contract)
                catalog.ValidateCallable(new(Id, Id, "draft", contract.Description, contract.Input, contract.Grants, contract.Outcomes));
        }
        catch (InvalidDataException e) { return [e.Message]; }
        if (Callable?.Outcomes != null && !HasExplicitBoundary) errors.Add("Named terminal outcomes require Workflow Input and Return activities.");
        if (HasExplicitBoundary)
        {
            if (Data == null || Callable?.Input.Type != "schema" || Callable.Outcomes == null)
                errors.Add("Workflow Input and Return require declared typed input and output contracts.");
            if (Rows.Count(r => r.Kind == "Workflow Input") != 1 || Rows.FirstOrDefault(r => r.Id == Start)?.Kind != "Workflow Input")
                errors.Add("An explicit workflow must have exactly one Workflow Input at its entry.");
            if (!Rows.Any(r => r.Kind == "Return")) errors.Add("Implement the declared output contract with a Return activity.");
            foreach (var r in Rows)
            {
                if (r.Routes.Any(e => e.To == Start)) errors.Add($"{r.Id} · Workflow Input cannot be reactivated. Loop over an internal region instead.");
                if (r.Kind == "Return" && (r.Routes.Length != 1 || r.Routes[0].Id != "done" || r.Routes[0].To != "$finish"))
                    errors.Add($"{r.Id} · Return completes the declared outcome directly and cannot continue execution.");
                if (r.Kind != "Return" && r.Routes.Any(e => e.To == "$finish"))
                    errors.Add($"{r.Id} · Connect terminal execution paths to a Return activity.");
            }
        }
        if (Scheduling != null && !UsesExplicitScheduling) errors.Add("Unsupported scheduling contract.");
        if (UsesExplicitScheduling && (Data == null || !HasExplicitBoundary)) errors.Add("Explicit scheduling requires typed Workflow Input and Return boundaries.");
        if (!UsesExplicitScheduling && Rows.Any(r => r.Kind is "Merge" or "Join")) errors.Add("Merge and Join require explicit scheduling.");
        var ids = Rows.Select(r => r.Id).ToHashSet();
        if (ids.Count != Rows.Length || !ids.Contains(Start))
            errors.Add("Choose one entry and use unique block IDs.");
        foreach (var row in Rows)
        {
            void Error(string message) => errors.Add($"{row.Id} · {message}");
            if (
                !Identifier(row.Id)
                || Data != null && row.Id == "failure" && Rows.Any(r => r.Routes?.Any(e => e.Id == "failed") == true)
                || row.Id is "input" or "vars" or "root" or "ports" or "error"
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
                        m.Id == row.Model && ModelAllowed(m, Id)
                    )
                )
                    Error(catalog.Models.Count == 0 ? "Select a provider connection and enter a model identifier." : "Model profile unavailable.");
            }
            if (row.StreamResponse && (row.Provider == null && row.InferenceSettings?.ContainsKey("provider") != true || !row.IsAi))
                Error("Live responses require a named provider on an Agent or Inference activity.");
            if (row.Kind is "Call workflow" or "Loop" && (row.Tools?.Length != 1 || !catalog.TryCallable(row.Tools[0], out _)))
                Error("Select exactly one callable workflow.");
            if (Data == null && row.Kind == "Call workflow" && row.Tools is [var binding] && catalog.TryCallable(binding, out var callable) && !Binding.IsMatch(row.Text))
            {
                try { callable.Input.Validate(row.Text); }
                catch (Exception e) when (e is InvalidDataException or JsonException) { Error("Literal input does not match the callable contract."); }
            }
            if (row.Kind == "Intelligent Dispatch" && row.Tools is not { Length: > 0 }) Error("Assign at least one callable workflow.");
            if (row.Kind == "Managed Inference" && row.Tools is { Length: > 0 }) Error("Managed Inference does not invoke tools.");
            if (row.History && row.Kind != "Managed Agent") Error("Managed conversation history belongs to Managed Agent only.");
            if (row.IsCustomAi && (row.InferenceSettings?.ContainsKey("skills") == true || row.History || row.Skills is { Length: > 0 } || row.Instructions != null || row.StreamResponse))
                Error("Custom activities use only their explicit Context; managed history, skills, instructions and text streaming are unavailable.");
            if (row.Instructions != null && (row.Kind is not ("Managed Inference" or "Managed Agent" or "Intelligent Dispatch") || row.Instructions.Length > 8192))
                Error("Instructions require a managed activity or Intelligent Dispatch and must fit the text bound.");
            if (pinned.Rows.Single(r => r.Id == row.Id).ContextWorkflow is { } management)
            {
                if (!row.IsCustomAi || !catalog.TryCallable(management.Binding, out var manager) || manager.Input.Contract is not { } managerInput ||
                    !ValueSchema.Compile(ContextContract.Schema).AssignableTo(ValueSchema.Compile(managerInput)) ||
                    manager.Outcomes?.SingleOrDefault(o => o.Id == management.Outcome) is not { } terminal ||
                    !ValueSchema.Compile(terminal.Schema).AssignableTo(ValueSchema.Compile(ContextContract.Schema)) || management.Revision != catalog.ToolRevision(management.Binding))
                    Error("Select a pinned Context-to-Context callable and an explicit Context output outcome.");
            }
            if (row.Kind == "Intelligent Dispatch" && row.Tools?.Any(t => !catalog.TryCallable(t, out _)) == true)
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
            if ((row.CancellationSources != null || row.Kind is "Cancel" or "Race" or "Wait for settlement") && !UsesExplicitScheduling)
                Error("Cancellation and settlement require explicit scheduling.");
            if (row.CancellationSources is { } subscriptions && (subscriptions.Length > 16 || subscriptions.Distinct().Count() != subscriptions.Length ||
                subscriptions.Any(source => source == row.Id || !Rows.Any(r => r.Id == source && r.Kind is "Cancel" or "Race")) ||
                row.Kind is "Workflow Input" or "Return" or "Join" or "Merge" or "Parallel" or "Wait for settlement"))
                Error("Select distinct cancellation sources on cancellable activities, not execution boundaries or synchronisation nodes.");
            if (row.RepeatOutcome != null && row.Kind != "Loop") Error("Only Loop selects a repeat outcome.");
            if (row.Kind == "Loop")
            {
                if (!UsesExplicitScheduling) Error("Loop requires explicit scheduling.");
                if (row.Tools is [var bodyBinding] && catalog.TryCallable(bodyBinding, out var body))
                {
                    var repeat = body.Outcomes?.SingleOrDefault(o => o.Id == row.RepeatOutcome);
                    if (repeat == null || body.Outcomes!.Length < 2 || !ValueSchema.Compile(repeat.Schema).AssignableTo(ValueSchema.Compile(JsonSerializer.SerializeToElement(body.Input.Schema()))))
                        Error("Select a repeat outcome compatible with the body input and at least one terminal outcome.");
                }
            }
            if (row.Outcome != null && row.Kind != "Return") Error("Only Return selects a workflow terminal outcome.");
            if (Data == null && row.ToolAssignmentIds != null) Error("Callable outcome ports require typed workflow data.");
            if (Data == null && row.Kind is "Construct Object" or "Construct Array" or "Convert" or "Fallback" or "Format text")
                Error("This activity requires typed workflow data.");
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
            if (row.Routes.Any(e => e.Output != null) && (Data == null || row.Kind != "Choice")) Error("Literal output ports require a typed Choice activity.");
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
            string[] ports;
            try
            {
                ports = Data != null && new TypedWorkflow(pinned, catalog).ProjectsCallableOutcomes(row)
                ? new TypedWorkflow(pinned, catalog).DeclaredOutcomes(row).Select(o => o.Id).ToArray()
                : extension is { DynamicExits: false } ? extension.Exits : Ports(row);
            }
            catch (InvalidDataException e) { Error(e.Message); continue; }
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
                    || (!ports.Contains(route.Id) && route.Id is not ("failed" or "operational"))
                    || (route.To != "$finish" && (route.To == null || !ids.Contains(route.To)))
                )
                    Error($"Connect exit {route.Label}.");
            foreach (
                var template in new[] { row.Text, row.Operand, row.Provider, row.Model, row.ReasoningEffort }
            )
                foreach (Match match in Binding.Matches(template ?? ""))
                    if (
                        match.Groups[1].Value is not ("input" or "vars")
                        && !(Data != null && match.Groups[1].Value == "ports")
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

    internal string Native(Catalog catalog)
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
            if (row.Kind == "Loop") node["iterations"] = LoopNative(row);
            if (UsesExplicitScheduling && (row.CancellationSources is { Length: > 0 } || row.IsCustomAi)) node["operation"] = OperationNative(row);
            if (UsesExplicitScheduling) node["customProperties"] = new JsonObject { ["mergeMode"] = row.Kind == "Join" ? "Merge" : "Cascade" };
            foreach (var field in descriptor?.Configuration ?? [])
                node[field.Name] = Literal(field.Type, row.Configuration?.GetValueOrDefault(field.Name, field.Default) ?? field.Default);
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
        if (Scheduling != null) custom["xinScheduling"] = Scheduling;
        if (Callable != null) custom["xinCallable"] = JsonSerializer.SerializeToNode(pinned.Callable, Json);
        if (LocalTypes != null) custom["xinLocalTypes"] = JsonSerializer.SerializeToNode(pinned.LocalTypes, Json);
        if (Data != null) custom["xinData"] = JsonSerializer.SerializeToNode(pinned.Data, Json);
        if (pinned.TypeDependencies != null) custom["xinTypeDependencies"] = JsonSerializer.SerializeToNode(pinned.TypeDependencies);
        native["customProperties"] = custom;
        return native.ToJsonString(Json);
    }

    private static JsonNode OperationNative(WorkflowRow row) => JsonSerializer.SerializeToNode(new
    { id = row.Id + "__operation", type = "Xin.AsyncOperationBlock", version = 1, runAsynchronously = true })!;

    private static JsonNode LoopNative(WorkflowRow row) => JsonSerializer.SerializeToNode(new
    {
        id = row.Id + "__while",
        type = "Elsa.While",
        version = 1,
        condition = new { typeName = "Boolean", expression = new { type = "XinLoopContinue" } },
        body = new { id = row.Id + "__iteration", type = "Xin.LoopIterationBlock", version = 1 }
    })!;

    internal static CallableContract? ReadContract(JsonElement def)
    {
        if (!def.TryGetProperty("customProperties", out var properties)) return null;
        Fields.Object(properties, "xinCallable", "xinLocalTypes", "xinData", "xinTypeDependencies", "xinScheduling");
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
                Fields.Object(activity, ["id", "type", "version", "settings", "customProperties", "operation", .. (descriptor?.Kind == "Loop" ? new[] { "iterations" } : []), .. (descriptor?.Configuration ?? []).Select(f => f.Name)]);
                var settings = activity.GetProperty("settings");
                Fields.Object(settings, "typeName", "expression");
                Fields.Object(settings.GetProperty("expression"), "type", "value");
                if (
                    Fields.Number(activity, "version", 1) != (descriptor?.Version ?? 1)
                    || settings.GetProperty("typeName").GetString() != "String"
                )
                    throw new InvalidDataException("Unsupported block settings.");
                if (descriptor == null)
                    throw new InvalidDataException("Unsupported graph activity.");
                var expr = activity.GetProperty("settings").GetProperty("expression");
                if (expr.GetProperty("type").GetString() != "Literal")
                    throw new InvalidDataException("Expected literal block settings.");
                var row = JsonSerializer.Deserialize<WorkflowRow>(
                    expr.GetProperty("value").GetString()!,
                    Json
                )!;
                if (activity.TryGetProperty("operation", out var operation) &&
                    (row.CancellationSources is not { Length: > 0 } && !row.IsCustomAi || !JsonNode.DeepEquals(JsonNode.Parse(operation.GetRawText()), OperationNative(row))))
                    throw new InvalidDataException("Native operation differs from the pinned contract.");
                if (row.Kind == "Loop" && (!activity.TryGetProperty("iterations", out var iterations) || !JsonNode.DeepEquals(JsonNode.Parse(iterations.GetRawText()), LoopNative(row))))
                    throw new InvalidDataException("Native Loop semantics differ from the pinned contract.");
                if (descriptor.Kind != row.Kind)
                    throw new InvalidDataException("Activity type mismatch.");
                foreach (var field in descriptor?.Configuration ?? [])
                {
                    var value = row.Configuration?.GetValueOrDefault(field.Name, field.Default) ?? field.Default;
                    var stored = JsonNode.Parse(activity.GetProperty(field.Name).GetRawText());
                    if (!JsonNode.DeepEquals(stored, Literal(field.Type, value)))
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
            custom.ValueKind == JsonValueKind.Object && custom.TryGetProperty("xinTypeDependencies", out var deps) ? deps.Deserialize<string[]>() : null,
            custom.ValueKind == JsonValueKind.Object && custom.TryGetProperty("xinScheduling", out var scheduling) ? scheduling.GetString() : null
        );
        foreach (var activity in root.GetProperty("activities").EnumerateArray())
        {
            var row = rows.Single(r => r.Id == activity.GetProperty("id").GetString());
            var hasMetadata = activity.TryGetProperty("customProperties", out var metadata);
            if (graph.UsesExplicitScheduling)
            {
                if (!hasMetadata) throw new InvalidDataException("Missing pinned merge semantics.");
                Fields.Object(metadata, "mergeMode");
                if (Fields.Text(metadata, "mergeMode", 16) != (row.Kind == "Join" ? "Merge" : "Cascade"))
                    throw new InvalidDataException("Activity merge semantics differ from the scheduling contract.");
            }
            else if (hasMetadata) throw new InvalidDataException("Unexpected activity scheduling metadata.");
        }
        // Only drafts may depend on a mutable catalogue alias. Imported native definitions
        // already have a content hash, so all their schemas must be self-contained.
        foreach (var schema in graph.LocalTypes?.Values ?? Enumerable.Empty<JsonElement>()) ValueSchema.Compile(schema);
        if (graph.Data != null)
        {
            graph.Data.Pin(new Dictionary<string, JsonElement>());
            foreach (var row in rows)
            {
                if (row.ResponseSchema is { } response) ValueSchema.Compile(response);
                if (row.ContextWorkflow is { Revision: null }) throw new InvalidDataException("Missing Context workflow revision.");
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
