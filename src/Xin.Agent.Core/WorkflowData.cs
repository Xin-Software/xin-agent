using System.Text.Json;
using System.Text.Json.Serialization;

namespace Xin.Agent.Core;

internal delegate OperationalValue<JsonElement>? OperationalLookup(string identity);

public sealed record WorkflowVariable(string Name, string Scope, JsonElement Schema,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement InitialValue = default,
    string? Description = null, string? DisplayName = null)
{
    internal string Key => (Scope == "session" ? "vars.session." : "vars.") + Name;
}

public sealed record WorkflowData(int Version, WorkflowVariable[] Variables)
{
    internal WorkflowData Pin(IReadOnlyDictionary<string, JsonElement> definitions)
    {
        if (Version != 2 || Variables == null || Variables.Length > 32)
            throw new InvalidDataException("Expected workflow data version 2 and at most 32 variables.");
        HashSet<string> names = [];
        var variables = Variables.Select(v =>
        {
            if (v == null || !WorkflowDesign.Identifier(v.Name) || !names.Add(v.Name) || v.Name == "session" || v.Scope is not ("run" or "session"))
                throw new InvalidDataException("Invalid or duplicate variable declaration.");
            var schema = ValueSchema.Compile(v.Schema, definitions);
            if (v.InitialValue.ValueKind != JsonValueKind.Undefined) schema.Validate(v.InitialValue, v.Key);
            return v with { Schema = schema.Document };
        }).ToArray();
        return this with { Variables = variables };
    }
}

public sealed record ValueBinding(string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement Value = default,
    string? Source = null, Dictionary<string, ValueBinding>? Properties = null, ValueBinding? From = null, string? To = null, string? Rounding = null,
    string? Property = null, ValueBinding? Fallback = null, ValueBinding[]? Items = null)
{
    private static JsonElement Schema(string type) => JsonSerializer.SerializeToElement(new { type });
    internal IEnumerable<string> Sources()
    {
        if (Source != null) yield return Source;
        foreach (var child in Properties?.Values ?? Enumerable.Empty<ValueBinding>())
            if (child != null) foreach (var key in child.Sources()) yield return key;
        foreach (var child in Items ?? [])
            if (child != null) foreach (var key in child.Sources()) yield return key;
        if (Fallback != null) foreach (var key in Fallback.Sources()) yield return key;
        if (From != null) foreach (var key in From.Sources()) yield return key;
        if (Kind == "template" && Value.ValueKind == JsonValueKind.String)
            foreach (System.Text.RegularExpressions.Match match in WorkflowDesign.Binding.Matches(Value.GetString()!))
                yield return match.Value[2..^2];
    }

    internal void Check(ValueSchema target, Func<string, ValueSchema> source, string path, bool allowAbsent = false)
    {
        var propertyAccess = Kind is "has" or "require" or "coalesce" or "safe" or "optional";
        if (propertyAccess != (Property != null) || (Kind == "coalesce") != (Fallback != null) ||
            (Kind is "literal" or "template") != (Value.ValueKind != JsonValueKind.Undefined) ||
            (Kind == "reference" || propertyAccess) != (Source != null) || (Kind == "object") != (Properties != null) || (Kind == "array") != (Items != null) ||
            (Kind == "convert") != (From != null) || (Kind == "convert") != (To != null) || Rounding != null && (To != "integer" || Rounding is not ("exact" or "floor" or "ceiling" or "truncate")))
            throw new InvalidDataException($"{path} · Invalid binding fields.");
        switch (Kind)
        {
            case "has" or "require" or "coalesce" or "safe" or "optional":
                var fieldSchema = source(Source!).Property(Property!, false) ?? throw ValueSchema.Error(path, "Unknown property.");
                if (Kind == "optional") { if (allowAbsent && fieldSchema.AssignableTo(target)) return; break; }
                if (Kind == "has") { if (PrimitiveInput("boolean").AssignableTo(target)) return; break; }
                if (Kind == "coalesce") Fallback!.Check(target, source, path + ".fallback");
                if (Kind == "safe" && !target.AcceptsNull()) break;
                if (fieldSchema.NonNullAssignableTo(target)) return;
                break;
            case "literal": target.Validate(Value, path); return;
            case "reference":
                if (source(Source!).AssignableTo(target)) return;
                break;
            case "template" when Value.ValueKind == JsonValueKind.String:
                foreach (var key in Sources()) source(key);
                if (target.Type == "string") return;
                break;
            case "convert" when To == "integer" && Rounding != null:
                From!.Check(PrimitiveInput("number"), source, path);
                if (target.Type is "integer" or "number") return;
                break;
            case "convert" when To is "integer" or "number":
                From!.Check(ValueSchema.Compile(Schema("string")), source, path);
                if (To == target.Type || To == "integer" && target.Type == "number") return;
                break;
            case "convert" when To == "parse-json":
                From!.Check(PrimitiveInput("string"), source, path);
                return;
            case "convert" when To == "json-text" && target.Type == "string":
                if (From!.Kind == "reference" && From.Source != null)
                    From.Check(source(From.Source), source, path);
                else if (From.Kind != "literal" || From.Value.ValueKind == JsonValueKind.Undefined)
                    throw new InvalidDataException($"{path} · Select a value to serialise.");
                return;
            case "array" when target.Type == "array":
                if (target.Document.TryGetProperty("enum", out _)) break;
                var maximum = target.Document.TryGetProperty("maxItems", out var limit) ? limit.GetInt32() : 256;
                if (Items!.Length > maximum) throw ValueSchema.Error(path, "Too many array inputs.");
                var itemSchema = ValueSchema.Compile(target.Document.GetProperty("items"));
                for (var index = 0; index < Items.Length; index++)
                    (Items[index] ?? throw ValueSchema.Error(path, "Missing array input.")).Check(itemSchema, source, path + "[" + index + "]", allowAbsent: true);
                return;
            case "object" when target.Type is "object" or "context":
                if (target.Document.TryGetProperty("enum", out _)) break;
                var objectContract = target.Type == "context" ? ContextContract.Structure : target.Document;
                if (objectContract.TryGetProperty("required", out var required) &&
                    required.EnumerateArray().Any(p => !Properties!.ContainsKey(p.GetString()!)))
                    throw new InvalidDataException($"{path} · Missing required object property.");
                foreach (var (name, field) in Properties!)
                {
                    var property = target.Property(name, false);
                    if (property == null || field == null) throw new InvalidDataException($"{path} · Undeclared object property.");
                    field.Check(property, source, path + "." + name, allowAbsent: !objectContract.TryGetProperty("required", out var requiredFields) || !requiredFields.EnumerateArray().Any(p => p.GetString() == name));
                }
                return;
        }
        throw new InvalidDataException($"{path} · {Kind} binding is incompatible with {target.Type}.");
    }

    private static ValueSchema PrimitiveInput(string type) => ValueSchema.Compile(Schema(type));

    internal JsonElement Resolve(Func<string, JsonElement> reference) =>
        ResolveOperational(key => new Successful<JsonElement>(reference(key))) switch
        {
            Successful<JsonElement> success => success.Value,
            _ => throw new InvalidOperationException("A successful-only adapter received an operational case.")
        };

    internal OperationalValue<JsonElement> ResolveOperational(Func<string, OperationalValue<JsonElement>> reference)
    {
        OperationalValue<JsonElement> Success(JsonElement value) => new Successful<JsonElement>(value);
        OperationalValue<JsonElement> Combine(IEnumerable<KeyValuePair<string, OperationalValue<JsonElement>>> inputs,
            Func<IReadOnlyDictionary<string, JsonElement>, JsonElement> construct)
        {
            // Undefined successful values represent explicit optional omission within a binding.
            var resolved = FunctionalInputs.Resolve(inputs.Select(p => new OperationalInput(p.Key, false,
                p.Value is Successful<JsonElement> success && success.Value.ValueKind == JsonValueKind.Undefined ? (OperationalValue<JsonElement>?)null : p.Value)));
            return FunctionalBinding.Map<IReadOnlyDictionary<string, JsonElement>, JsonElement>(resolved.Value, values => Success(construct(values)));
        }
        switch (Kind)
        {
            case "literal": return Success(Value);
            case "reference": return reference(Source!);
            case "object":
                return Combine(Properties!.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p =>
                    new KeyValuePair<string, OperationalValue<JsonElement>>(p.Key, p.Value.ResolveOperational(reference))),
                    values => JsonSerializer.SerializeToElement(values));
            case "array":
                return Combine(Items!.Select((item, index) => new KeyValuePair<string, OperationalValue<JsonElement>>(
                    index.ToString("D3", System.Globalization.CultureInfo.InvariantCulture), item.ResolveOperational(reference))),
                    values => JsonSerializer.SerializeToElement(values.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Value).ToArray()));
            case "template":
                return Combine(Sources().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(key =>
                    new KeyValuePair<string, OperationalValue<JsonElement>>(key, reference(key))), values => RenderTemplate(key => values[key]));
            case "convert":
                return FunctionalBinding.Map<JsonElement, JsonElement>(From!.ResolveOperational(reference), value => Success(To switch
                {
                    "json-text" => JsonSerializer.SerializeToElement(value.GetRawText()),
                    "parse-json" => ParseText(value),
                    _ => ConvertNumber(value)
                }));
            case "has" or "require" or "coalesce" or "safe" or "optional":
                return FunctionalBinding.Map<JsonElement, JsonElement>(reference(Source!), parent =>
                {
                    if (Kind == "coalesce" && !(TryProperty(parent, Property!, out var field) && field.ValueKind != JsonValueKind.Null))
                        return Fallback!.ResolveOperational(reference);
                    return Success(ReadProperty(_ => parent));
                });
            default: throw new InvalidDataException("Unsupported binding.");
        }
    }

    internal static bool TryProperty(JsonElement parent, string property, out JsonElement value)
    {
        value = default;
        if (parent.ValueKind == JsonValueKind.Object) return parent.TryGetProperty(property, out value);
        if (parent.ValueKind != JsonValueKind.Array || !int.TryParse(property, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var index) || index.ToString(System.Globalization.CultureInfo.InvariantCulture) != property || index < 0 || index >= parent.GetArrayLength()) return false;
        value = parent[index];
        return true;
    }

    private JsonElement ReadProperty(Func<string, JsonElement> reference)
    {
        var parent = reference(Source!);
        JsonElement field = default;
        bool present = TryProperty(parent, Property!, out field);
        if (Kind == "optional") return present ? field : default;
        if (Kind == "has") return JsonSerializer.SerializeToElement(present);
        if (present && field.ValueKind != JsonValueKind.Null) return field;
        if (Kind == "coalesce") return Fallback!.Resolve(reference);
        if (Kind == "safe") return JsonSerializer.SerializeToElement<object?>(null);
        throw ValueSchema.Error("property", "Required property is missing or null.");
    }

    private JsonElement RenderTemplate(Func<string, JsonElement> reference)
    {
        var template = Value.GetString()!;
        var result = new System.Text.StringBuilder();
        var offset = 0;
        foreach (System.Text.RegularExpressions.Match match in WorkflowDesign.Binding.Matches(template))
        {
            var element = reference(match.Value[2..^2]);
            var value = element.ValueKind == JsonValueKind.String ? element.GetString()! : element.GetRawText();
            if (result.Length + match.Index - offset + value.Length > 8192)
                throw ValueSchema.Error("template", "Expanded text exceeds the input limit.");
            result.Append(template, offset, match.Index - offset).Append(value);
            offset = match.Index + match.Length;
        }
        if (result.Length + template.Length - offset > 8192)
            throw ValueSchema.Error("template", "Expanded text exceeds the input limit.");
        return JsonSerializer.SerializeToElement(result.Append(template, offset, template.Length - offset).ToString());
    }

    private static InvalidDataException ConversionError(string message)
    {
        var error = ValueSchema.Error("conversion", message);
        error.Data["xin.diagnostic"] = "conversion";
        return error;
    }

    private static JsonElement ParseText(JsonElement text)
    {
        try { return JsonSerializer.Deserialize<JsonElement>(text.GetString()!); }
        catch (JsonException) { throw ConversionError("Text is not a valid JSON value."); }
    }

    private JsonElement ConvertNumber(JsonElement value)
    {
        if (Rounding != null && ValueSchema.Numeric(value, out var numberValue))
        {
            return JsonSerializer.SerializeToElement(Rounding switch
            {
                "floor" => decimal.Floor(numberValue),
                "ceiling" => decimal.Ceiling(numberValue),
                "truncate" => decimal.Truncate(numberValue),
                "exact" when decimal.Truncate(numberValue) == numberValue => numberValue,
                _ => throw ConversionError("Number cannot be converted exactly to integer.")
            });
        }
        if (value.ValueKind == JsonValueKind.String)
        {
            try
            {
                var number = JsonSerializer.Deserialize<JsonElement>(value.GetString()!);
                ValueSchema.Compile(Schema(To!)).Validate(number);
                return number;
            }
            catch (Exception e) when (e is InvalidDataException or JsonException) { }
        }
        throw ConversionError($"Cannot convert text to {To}.");
    }
}

internal sealed class TypedWorkflow(WorkflowDesign graph, Catalog catalog)
{
    internal static ValueSchema Primitive(string type) => ValueSchema.Compile(JsonSerializer.SerializeToElement(new { type }));
    internal static readonly IReadOnlyDictionary<string, ValueSchema> Settings = new Dictionary<string, ValueSchema>
    {
        ["skills"] = ResourceList(),
        ["tools"] = ResourceList(),
        ["provider"] = Primitive("string"),
        ["model"] = Primitive("string"),
        ["reasoningEffort"] = ValueSchema.Compile(JsonSerializer.SerializeToElement(new { type = "string", @enum = new[] { "none", "low", "medium", "high" } })),
        ["temperature"] = Range("number", 0, 2),
        ["maxOutputTokens"] = Range("integer", 1, 16384),
        ["contextBytes"] = Range("integer", 256, ExecutionLimits.MaximumContextBytes)
    };
    private static ValueSchema ResourceList() => ValueSchema.Compile(JsonSerializer.SerializeToElement(new { type = "array", items = new { type = "string" }, maxItems = 16 }));
    internal WorkflowRow ConfigureOperational(WorkflowRow row, OperationalLookup values) => Configure(row, binding => ResolveValue(binding, values));
    internal JsonElement ResolveValue(ValueBinding binding, OperationalLookup values) =>
        ResolveOperational(binding, values) is Successful<JsonElement> success ? success.Value : throw new InvalidOperationException("An unsuccessful value bypassed functional preflight.");
    private WorkflowRow Configure(WorkflowRow row, Func<ValueBinding, JsonElement> resolve)
    {
        static string[] SelectResources(JsonElement value, string[]? permitted)
        {
            var selected = value.Deserialize<string[]>()!;
            if (selected.Distinct().Count() != selected.Length || selected.Except(permitted ?? []).Any())
                throw new InvalidDataException("resource_selection_denied");
            return selected;
        }
        foreach (var (key, binding) in row.InferenceSettings ?? [])
        {
            var value = resolve(binding);
            Settings[key].Validate(value, key);
            row = key switch
            {
                "skills" => row with { Skills = SelectResources(value, row.Skills) },
                "tools" => row with { Tools = SelectResources(value, row.Tools) },
                "provider" => row with { Provider = value.GetString() },
                "model" => row with { Model = value.GetString()! },
                "reasoningEffort" => row with { ReasoningEffort = value.GetString() },
                "temperature" => row with { Temperature = value.GetSingle() },
                "maxOutputTokens" => row with { MaxOutputTokens = (int)value.GetDecimal() },
                "contextBytes" => row with { ContextBytes = (int)value.GetDecimal() },
                _ => throw new InvalidDataException("invalid_model_settings")
            };
        }
        // Resolve only effective assignments; persist this result once per activity occurrence.
        var trusted = (row.Tools ?? []).Where(key => row.ArgumentsFor(key) is { Count: > 0 }).ToDictionary(key => key,
            key => row.ArgumentsFor(key)!.ToDictionary(p => p.Key, p => new ValueBinding("literal", resolve(p.Value))));
        return row with { ToolArguments = trusted.Count == 0 ? null : trusted };
    }

    private static ValueSchema Range(string type, int minimum, int maximum) =>
        ValueSchema.Compile(JsonSerializer.SerializeToElement(new { type, minimum, maximum }));
    internal static readonly ValueSchema Failure = ValueSchema.Compile(JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            code = new { type = "string" },
            message = new { type = "string" },
            evidence = new
            {
                type = "object",
                properties = new { runId = new { type = "string" }, visitId = new { type = "string" } },
                required = new[] { "runId", "visitId" },
                additionalProperties = false
            }
        },
        required = new[] { "code", "message" },
        additionalProperties = false
    }));

    internal static string PortKey(WorkflowRow row, string outcome) => $"ports.{row.Id}.{outcome}";

    internal bool ProjectsCallableOutcomes(WorkflowRow row) =>
        row.Kind == "Intelligent Dispatch" ||
        row.Kind is "Call workflow" or "Loop" && row.Tools is [var key] && catalog.TryCallable(key, out var target) && target.Outcomes != null;

    internal bool IndependentOutputs(WorkflowRow row) => row.Kind is "Choice" or "Race" || ProjectsCallableOutcomes(row);

    internal bool OperationalReturn(WorkflowRow row) => row.Kind == "Return" && graph.Callable?.Outcomes != null && row.Outcome == null;

    internal WorkflowOutcome[] DeclaredOutcomes(WorkflowRow row)
    {
        if (OperationalReturn(row)) return [];
        if (row.Kind == "Race") { CheckRaceDependencies(row, []); return RaceInputs(row).Select(p => new WorkflowOutcome(WorkflowOutcome.PortId(row.Id, p.Row.Id), p.Row.Title, Output(p.Row, p.Route.Id).Document)).ToArray(); }
        if (row.Kind is "Call workflow" or "Loop" && row.Tools is [var key] && catalog.TryCallable(key, out var target) && target.Outcomes != null)
            return target.Outcomes.Where(o => row.Kind != "Loop" || o.Id != row.RepeatOutcome).Select(o => o with { Id = WorkflowOutcome.PortId(row.Id, o.Id) }).ToArray();
        if (row.Kind == "Intelligent Dispatch")
        {
            var outcomes = new List<WorkflowOutcome>();
            foreach (var binding in row.Tools ?? [])
            {
                if (!catalog.TryCallable(binding, out var callable)) continue;
                if (row.ToolAssignmentIds?.GetValueOrDefault(binding) is not { } assignment || !WorkflowDesign.Identifier(assignment))
                    throw new InvalidDataException("Assign a stable ID to each configured callable.");
                var terminal = callable.Outcomes ?? throw new InvalidDataException("Declare callable terminal outcomes.");
                outcomes.AddRange(terminal.Select(o => new WorkflowOutcome(WorkflowOutcome.PortId(assignment, o.Id), callable.Name + " · " + o.Label, o.Schema)));
            }
            if (outcomes.Select(o => o.Id).Distinct().Count() != outcomes.Count) throw new InvalidDataException("Duplicate callable output port.");
            return outcomes.ToArray();
        }
        return row.Routes.Where(r => r.Id is not ("failed" or "operational")).Select(r => new WorkflowOutcome(r.Id, r.Label, Output(row, r.Id).Document)).ToArray();
    }

    private void CheckRaceDependencies(WorkflowRow row, HashSet<string> path)
    {
        if (path.Count >= 64 || !path.Add(row.Id)) throw new InvalidDataException("Cyclic Race contracts.");
        foreach (var input in RaceInputs(row).Where(p => p.Row.Kind == "Race")) CheckRaceDependencies(input.Row, path);
        path.Remove(row.Id);
    }

    internal (WorkflowRow Row, WorkflowRoute Route)[] RaceInputs(WorkflowRow race) => graph.Rows
        .SelectMany(row => row.Routes.Where(route => route.To == race.Id).Select(route => (row, route))).ToArray();

    private ValueSchema Response(WorkflowRow row) => row.ResponseSchema is { } schema ? ValueSchema.Compile(schema) : Primitive("string");

    internal static JsonElement Add(JsonElement left, JsonElement right, string type)
    {
        Primitive(type).Validate(right, "operand");
        var a = left.GetDecimal();
        var b = right.GetDecimal();
        var sum = a + b;
        if (Units(a) + Units(b) != Units(sum)) throw new InvalidDataException("Addition exceeds the supported decimal precision.");
        return JsonSerializer.SerializeToElement(sum);
    }

    private static System.Numerics.BigInteger Units(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        var mantissa = ((System.Numerics.BigInteger)(uint)bits[2] << 64) | ((System.Numerics.BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
        var units = mantissa * System.Numerics.BigInteger.Pow(10, 28 - ((bits[3] >> 16) & 255));
        return bits[3] < 0 ? -units : units;
    }

    internal ValueSchema ReturnContract(WorkflowRow row) => ValueSchema.Compile(
        graph.Callable?.Outcomes?.SingleOrDefault(o => o.Id == row.Outcome)?.Schema
        ?? throw new InvalidDataException("Select a declared terminal outcome for Return."));

    internal ValueSchema Output(WorkflowRow row, string outcome)
    {
        if (outcome == "failed") return Failure;
        if (row.Kind == "Race" || ProjectsCallableOutcomes(row)) return ValueSchema.Compile(DeclaredOutcomes(row).SingleOrDefault(o => o.Id == outcome)?.Schema
            ?? throw new InvalidDataException("Unknown callable output port."));
        return row.Kind == "Choice" ? ValueSchema.Compile(row.Routes.Single(r => r.Id == outcome).Output?.Schema
            ?? throw new InvalidDataException("Declare a type and literal value for each Choice option.")) : Output(row);
    }

    internal Dictionary<string, JsonElement> OutputContracts(WorkflowRow row) =>
        DeclaredOutcomes(row).ToDictionary(o => o.Id, o => o.Schema);

    internal static string[] Operators(ValueSchema left)
    {
        var ops = new List<string>();
        if (left.Type is not ("object" or "array")) ops.Add("equals");
        if (!left.Nullable && left.Type is ("integer" or "number")) ops.AddRange(["greater", "atLeast"]);
        if (left.Nullable) ops.AddRange(["isNull", "isNotNull"]);
        return ops.ToArray();
    }

    internal static ValueSchema Comparison(ValueSchema left)
    {
        var type = left.Type is "integer" or "number" ? "number" : left.Type;
        return left.Nullable && type != "null" ? ValueSchema.Compile(JsonSerializer.SerializeToElement(new { type = new[] { type, "null" } })) : Primitive(type);
    }

    internal WorkflowVariable Variable(WorkflowRow row) => graph.Data!.Variables.SingleOrDefault(v => v.Name == row.Variable &&
        v.Scope == (row.VariableScope ?? "run")) ?? throw new InvalidDataException("Unknown declared variable.");

    internal ValueSchema Output(WorkflowRow row)
    {
        if (row.Kind == "Race" || ProjectsCallableOutcomes(row)) throw new InvalidDataException("Select a callable outcome port, not the whole activity.");
        if (catalog.SelectedTool(row) is { } tool) return ValueSchema.Compile(tool.OutputSchema);
        if (catalog.Activities.GetValueOrDefault(row.Kind)?.OutputSchema is { } result) return ValueSchema.Compile(result);
        return row.Kind switch
        {
            "Workflow Input" => ValueSchema.Compile(graph.Callable?.Input.Contract ?? throw new InvalidDataException("Declare the workflow input contract.")),
            "Return" => OperationalReturn(row) ? Primitive("null") : ReturnContract(row),
            "Set variable" => ValueSchema.Compile(Variable(row).Schema),
            "Condition" or "Confirmation" => Primitive("boolean"),
            "Parallel" or "Merge" or "Join" or "Cancel" or "Wait for settlement" => Primitive("null"),
            "Construct Object" or "Construct Array" or "Convert" or "Fallback" => ValueSchema.Compile(row.ResponseSchema ?? throw new InvalidDataException("Declare the activity result contract.")),
            "Format text" => Primitive("string"),
            "Text input" when row.ResponseSchema is { } answer => ValueSchema.Compile(answer),
            "Choice" => throw new InvalidDataException("Select a Choice output port, not the activity as a whole."),
            "Text input" => Primitive("string"),
            "Managed Inference" or "Managed Agent" => row.ResponseSchema is { } schema ? ValueSchema.Compile(schema) : Primitive("string"),
            _ => throw new InvalidDataException("Activity has no typed execution contract.")
        };
    }

    private (string Key, ValueSchema Schema, string[] Path) Source(string source)
    {
        var parts = source.Split('.');
        if (source == "error" || source.StartsWith("error.", StringComparison.Ordinal)) return ("error", Failure, parts[1..]);
        if (parts[0] == "ports")
        {
            if (parts.Length < 3) throw new InvalidDataException("Select an activity and output port.");
            var owner = graph.Rows.SingleOrDefault(r => r.Id == parts[1]);
            if (owner == null || !owner.Routes.Any(r => r.Id == parts[2])) throw new InvalidDataException("Unknown output port.");
            return (PortKey(owner, parts[2]), Output(owner, parts[2]), parts[3..]);
        }
        if (parts[0] == "failure" && parts.Length >= 2 && graph.Rows.Any(r => r.Id == parts[1] && r.Routes.Any(e => e.Id == "failed")))
            return ("failure." + parts[1], Failure, parts[2..]);
        if (parts[0] == "input" && graph.Callable != null)
            return ("input", ValueSchema.Compile(JsonSerializer.SerializeToElement(graph.Callable.Input.Schema())), parts[1..]);
        if (parts[0] == "vars")
        {
            var session = parts.ElementAtOrDefault(1) == "session";
            var count = session ? 3 : 2;
            var variable = graph.Data!.Variables.SingleOrDefault(v => v.Name == parts.ElementAtOrDefault(count - 1) &&
                v.Scope == (session ? "session" : "run")) ?? throw new InvalidDataException("Unknown variable binding.");
            return (variable.Key, ValueSchema.Compile(variable.Schema), parts[count..]);
        }
        var row = graph.Rows.SingleOrDefault(r => r.Id == parts[0]) ?? throw new InvalidDataException("Unknown activity binding.");
        return (row.Id, Output(row), parts[1..]);
    }

    internal ValueSchema SourceSchema(string source)
    {
        var (_, schema, path) = Source(source);
        foreach (var part in path) schema = schema.Property(part) ?? throw new InvalidDataException($"Property {source} is missing or optional.");
        return schema;
    }

    // Inspect only operational sources. Missing paths and successful expressions are not
    // evaluated: an operational continuation can legitimately bypass their producers.
    // Coalesce still inspects its fallback only when the present parent selects it.
    internal IEnumerable<UnsuccessfulInput> OperationalSources(ValueBinding binding,
        IReadOnlyDictionary<string, OperationalValue<JsonElement>> values) => OperationalSources(binding, key => values.TryGetValue(key, out var value) ? value : (OperationalValue<JsonElement>?)null);

    internal IEnumerable<UnsuccessfulInput> OperationalSources(ValueBinding binding, OperationalLookup values)
    {
        OperationalValue<JsonElement>? Read(string source)
        {
            var (key, _, path) = Source(source);
            if (values(key) is not { } value) return null;
            if (value is not Successful<JsonElement> success) return value;
            var current = success.Value;
            foreach (var part in path)
                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out current)) return null;
            return new Successful<JsonElement>(current);
        }
        if (binding.Kind == "literal") yield break;
        if (binding.Kind == "convert")
        {
            foreach (var item in OperationalSources(binding.From!, values)) yield return item;
            yield break;
        }
        if (binding.Kind is "object" or "array")
        {
            string Index(int index) => index.ToString("D3", System.Globalization.CultureInfo.InvariantCulture);
            var children = binding.Kind == "object" ? binding.Properties!.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select((property, index) => new KeyValuePair<string, ValueBinding>(Index(index) + "." + property.Key, property.Value)) : binding.Items!
                .Select((child, index) => new KeyValuePair<string, ValueBinding>(Index(index), child));
            foreach (var (id, child) in children)
                foreach (var item in OperationalSources(child, values)) yield return item with { Id = id + ":" + item.Id };
            yield break;
        }
        if (binding.Kind == "template")
        {
            foreach (var source in binding.Sources().Distinct(StringComparer.Ordinal))
                if (Read(source) is { } value && value is OperationalFailure or OperationalCancelled)
                    yield return new(source, value);
            yield break;
        }
        var parent = Read(binding.Source!);
        if (parent is { } operation && operation is OperationalFailure or OperationalCancelled)
            yield return new(binding.Source!, operation);
        else if (binding.Kind == "coalesce" && parent is { } present && present is Successful<JsonElement> success &&
            !(ValueBinding.TryProperty(success.Value, binding.Property!, out var field) && field.ValueKind != JsonValueKind.Null))
            foreach (var item in OperationalSources(binding.Fallback!, values)) yield return item;
    }

    internal OperationalValue<JsonElement> ResolveOperational(ValueBinding binding,
        IReadOnlyDictionary<string, OperationalValue<JsonElement>> values,
        Action<string, OperationalValue<JsonElement>>? observe = null) => ResolveOperational(binding, key => values.TryGetValue(key, out var value) ? value : (OperationalValue<JsonElement>?)null, observe);

    internal OperationalValue<JsonElement> ResolveOperational(ValueBinding binding, OperationalLookup values,
        Action<string, OperationalValue<JsonElement>>? observe = null) => binding.ResolveOperational(source =>
    {
        var (key, schema, path) = Source(source);
        if (values(key) is not { } value) throw new InvalidDataException($"Uninitialised {key}.");
        if (value is OperationalFailure or OperationalCancelled) observe?.Invoke(source, value);
        return FunctionalBinding.Map<JsonElement, JsonElement>(value, success =>
        {
            schema.Validate(success, key);
            foreach (var part in path) success = success.GetProperty(part);
            return new Successful<JsonElement>(success);
        });
    });

    internal void Check(WorkflowRow row, HashSet<string> available)
    {
        ValueSchema Binding(string key)
        {
            var (id, schema, path) = Source(key);
            if (id != "input" && !available.Contains(id) && !(available.Contains("$operational") && row.RecoveryInput == null)) throw new InvalidDataException($"{key} is not available on every incoming route.");
            foreach (var part in path) schema = schema.Property(part) ?? throw new InvalidDataException($"Property {key} is missing or optional.");
            return schema;
        }
        if (OperationalReturn(row) && (!available.Contains("$operational") || row.Value != null))
            throw new InvalidDataException("Return without an application outcome requires a guaranteed operational continuation and no value binding.");
        if (graph.UsesExplicitScheduling && row.Routes.Any(r => r.Id == "failed"))
            throw new InvalidDataException("Use an operational continuation and explicit recovery input instead of historical failed routes.");
        if (graph.UsesExplicitScheduling && row.Kind != "Parallel" &&
            DeclaredOutcomes(row).Length > 1 && !row.Routes.Any(r => r.Id == "operational"))
            throw new InvalidDataException("Connect an explicit operational continuation for failure and cancellation; application outcomes are mutually exclusive.");
        if (row.RecoveryInput != null)
        {
            if (row.Kind is "Workflow Input" or "Return" or "Parallel" or "Join" or "Merge" or "Race" or "Loop" or "Cancel" or "Wait for settlement" || row.Right != null)
                throw new InvalidDataException("Recovery input requires an ordinary single-input operation.");
            row.RecoveryInput.Check(Input(row) ?? Primitive("string"), key => key == "error" || key.StartsWith("error.", StringComparison.Ordinal) ? SourceSchema(key) : Binding(key), row.Id + ".recoveryInput");
        }
        foreach (var key in row.Tools ?? [])
            if (row.ToolRevisions?.GetValueOrDefault(key) != catalog.ToolRevision(key)) throw new InvalidDataException("Tool revision changed.");
        if (row.ToolContract is { } pinned && (catalog.PinTool(row) is not { } active ||
            pinned.Binding != active.Binding || pinned.Revision != active.Revision ||
            !JsonElement.DeepEquals(pinned.Input, active.Input) || !JsonElement.DeepEquals(pinned.Output, active.Output)))
            throw new InvalidDataException("Selected tool revision differs from the pinned contract.");
        var output = IndependentOutputs(row) ? null : Output(row);
        if (row.ToolAssignmentIds != null && (row.Kind != "Intelligent Dispatch" || row.ToolAssignmentIds.Values.Distinct().Count() != row.ToolAssignmentIds.Count ||
            row.ToolAssignmentIds.Any(p => !(row.Tools ?? []).Contains(p.Key) || !WorkflowDesign.Identifier(p.Value) || !catalog.TryCallable(p.Key, out _))))
            throw new InvalidDataException("Callable assignment IDs must uniquely identify configured workflows.");
        foreach (var route in row.Routes)
        {
            if (row.Kind == "Choice" && route.Id is not ("failed" or "operational"))
            {
                var port = route.Output ?? throw new InvalidDataException("Declare a type and literal value for each Choice option.");
                Output(row, route.Id).Validate(port.Value, row.Id + "." + route.Id);
            }
            else if (route.Output != null) throw new InvalidDataException("Literal output is only supported on Choice option ports.");
        }
        if (new[] { row.Provider, row.Model, row.ReasoningEffort }.Any(s => s != null && WorkflowDesign.Binding.IsMatch(s)))
            throw new InvalidDataException("Use an inferenceSettings binding for a dynamic provider, model or reasoning effort.");
        if (row.ToolArguments != null && row.ToolArguments.Any(pair => pair.Value == null || !(row.Tools ?? []).Contains(pair.Key)))
            throw new InvalidDataException("Bound arguments must identify a configured tool revision.");
        foreach (var tool in row.Tools ?? [])
        {
            catalog.TryCallable(tool, out var callable);
            if (row.Kind == "Intelligent Dispatch" && callable?.Outcomes != null && row.ToolAssignmentIds == null)
                throw new InvalidDataException("Assign callable outcome ports for this Inference activity.");
            if (row.ArgumentsFor(tool) is not { } bound) continue;
            if (row.Kind is not ("Managed Agent" or "Custom Agent" or "Intelligent Dispatch") || callable == null || !callable.Input.ObjectParameters())
                throw new InvalidDataException("Workflow-bound arguments require a callable object contract.");
            var parameters = ValueSchema.Compile(callable.Input.ToolParameters());
            if (parameters.Document.TryGetProperty("enum", out _)) throw new InvalidDataException("Cannot project enumerated objects.");
            foreach (var (key, binding) in bound)
            {
                var property = parameters.Property(key, false) ?? throw new InvalidDataException("Unknown bound callable property.");
                (binding ?? throw new InvalidDataException("Missing callable binding.")).Check(property, Binding, tool + "." + key);
            }
        }
        foreach (var (name, binding) in row.InferenceSettings ?? [])
        {
            if (row.Kind is not ("Managed Agent" or "Managed Inference" or "Custom Agent" or "Custom Inference" or "Intelligent Dispatch") || !Settings.TryGetValue(name, out var schema) || binding == null ||
                name is not ("skills" or "tools" or "model") && row.Provider == null && !row.InferenceSettings!.ContainsKey("provider"))
                throw new InvalidDataException("Select a named provider for inference setting bindings.");
            binding.Check(schema, Binding, name);
            if (binding.Kind == "literal" && name is ("tools" or "skills"))
            {
                var allowed = name == "tools" ? row.Tools : row.Skills;
                if (binding.Value.EnumerateArray().Any(v => !(allowed ?? []).Contains(v.GetString())))
                    throw new InvalidDataException("Resource selection exceeds the activity's configured resources.");
            }
        }
        if (row.Kind is "Managed Agent" or "Managed Inference" or "Custom Agent" or "Custom Inference" or "Intelligent Dispatch" && row.InferenceSettings is { Count: > 0 } settings)
        {
            string? Known(string key, string? configured) => settings.TryGetValue(key, out var bound)
                ? bound.Kind == "literal" ? bound.Value.GetString() : null : configured;
            var provider = Known("provider", row.Provider);
            var model = Known("model", row.Model);
            if (provider != null)
            {
                var resource = catalog.Resources.FirstOrDefault(r => r.Type == "provider" && r.Id == provider);
                if (resource?.Capabilities is not IWorkflowResourceValidation capabilities) throw new InvalidDataException("Unknown provider connection.");
                if (capabilities.Validate(row with { Model = model ?? "{{model}}", ReasoningEffort = Known("reasoningEffort", row.ReasoningEffort) }) is { } issue)
                    throw new InvalidDataException(issue);
            }
            else if (!settings.ContainsKey("provider") && model != null && model != "session.model" && !catalog.Models.Any(m => m.Id == model && WorkflowDesign.ModelAllowed(m, graph.Id)))
                throw new InvalidDataException("Model profile unavailable.");
        }
        if (WorkflowDesign.Human(row.Kind) && row.Value != null && row.Text != "")
            throw new InvalidDataException("Choose one prompt source.");
        if (row.ResponseSchema != null && row.Kind is not ("Managed Agent" or "Managed Inference" or "Text input" or "Construct Object" or "Construct Array" or "Convert" or "Fallback") || row.Schema != null ||
            row.Text.Length > 0 && !WorkflowDesign.Human(row.Kind) || row.Operand != null)
            throw new InvalidDataException("Choose typed inputs and routes for this workflow.");
        if (row.Kind is "Construct Object" or "Construct Array" or "Convert" or "Fallback" or "Format text")
        {
            var expected = row.Kind switch { "Construct Object" => "object", "Construct Array" => "array", "Convert" => "convert", "Fallback" => "coalesce", _ => "template" };
            if (row.Value?.Kind != expected) throw new InvalidDataException($"{row.Kind} requires a {expected} binding.");
            if (row.Kind == "Construct Object" && output!.Type is not ("object" or "context") || row.Kind == "Construct Array" && output!.Type != "array")
                throw new InvalidDataException("Construction requires the corresponding structured contract.");
        }
        if (row.Kind == "Set variable")
        {
            if (row.Op == "add" && (output!.Type is not ("integer" or "number") || output.Nullable || !available.Contains(Variable(row).Key)))
                throw new InvalidDataException("Add requires an initialised non-null numeric variable.");
        }
        if (row.Kind == "Condition")
        {
            if (row.Value?.Kind != "reference" || row.Value.Source == null) throw new InvalidDataException("Select a typed comparison source.");
            var left = Binding(row.Value.Source);
            var nullTest = row.Op is "isNull" or "isNotNull";
            if (!Operators(left).Contains(row.Op) || nullTest && row.Right != null)
                throw new InvalidDataException("Unsupported comparison for the selected type.");
            row.Value.Check(left, Binding, "left");
            if (!nullTest) (row.Right ?? throw new InvalidDataException("Missing right operand.")).Check(Comparison(left), Binding, "right");
        }
        else
        {
            if (row.Right != null) throw new InvalidDataException("Unexpected comparison operand.");
            var input = Input(row);
            if (WorkflowDesign.Human(row.Kind) && row.Value == null) new ValueBinding("template", JsonSerializer.SerializeToElement(row.Text)).Check(Primitive("string"), Binding, "prompt");
            else if (input != null) (row.Value ?? throw new InvalidDataException("Missing activity input.")).Check(input, Binding, "input");
            else if (row.Value != null) throw new InvalidDataException("Unexpected activity input.");
        }
    }

    internal static HashSet<string> OnOutcome(WorkflowRow row, string outcome, HashSet<string> before)
    {
        var next = before.ToHashSet();
        if (outcome == "operational") { next.Add("$operational"); return next; }
        if (row.RecoveryInput != null) next.Remove("$operational");
        foreach (var route in row.Routes) next.Remove(PortKey(row, route.Id));
        next.Add(PortKey(row, outcome));
        var failure = "failure." + row.Id;
        if (outcome == "failed") { next.Remove(row.Id); next.Add(failure); }
        else
        {
            next.Remove(failure);
            if (row.Kind is not ("Choice" or "Race") && !(row.Kind == "Intelligent Dispatch")) next.Add(row.Id);
            else next.Remove(row.Id);
            if (row.Kind == "Set variable") next.Add(row.VariableKey());
        }
        return next;
    }

    internal ValueSchema? Input(WorkflowRow row)
    {
        if (OperationalReturn(row)) return null;
        if (catalog.SelectedTool(row) is { } tool) return ValueSchema.Compile(tool.InputSchema);
        if (row.Kind is "Call workflow" or "Loop" && row.Tools is [var key] && catalog.TryCallable(key, out var target))
            return ValueSchema.Compile(JsonSerializer.SerializeToElement(target.Input.Schema()));
        return row.Kind switch
        {
            _ when catalog.Activities.GetValueOrDefault(row.Kind)?.InputSchema is { } input => ValueSchema.Compile(input),
            "Set variable" when row.Op == "add" => Primitive(Output(row).Type),
            "Set variable" or "Return" or "Construct Object" or "Construct Array" or "Convert" or "Fallback" or "Format text" => Output(row),
            "Custom Agent" or "Custom Inference" => ValueSchema.Compile(ContextContract.Schema),
            "Managed Agent" or "Managed Inference" or "Intelligent Dispatch" or "Text input" or "Confirmation" or "Choice" => Primitive("string"),
            _ => null
        };
    }
}
