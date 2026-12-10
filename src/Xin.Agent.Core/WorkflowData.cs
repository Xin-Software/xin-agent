using System.Text.Json;
using System.Text.Json.Serialization;

namespace Xin.Agent.Core;

public sealed record WorkflowVariable(string Name, string Scope, JsonElement Schema,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement InitialValue = default,
    string? Description = null, string? DisplayName = null)
{
    internal string Key => (Scope == "session" ? "vars.session." : "vars.") + Name;
}

public sealed record WorkflowData(int Version, WorkflowVariable[] Variables, JsonElement Result)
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
        return this with { Variables = variables, Result = ValueSchema.Compile(Result, definitions).Document };
    }
}

public sealed record ValueBinding(string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement Value = default,
    string? Source = null, Dictionary<string, ValueBinding>? Properties = null, ValueBinding? From = null, string? To = null, string? Rounding = null,
    string? Property = null, ValueBinding? Fallback = null)
{
    private static JsonElement Schema(string type) => JsonSerializer.SerializeToElement(new { type });
    internal IEnumerable<string> Sources()
    {
        if (Source != null) yield return Source;
        foreach (var child in Properties?.Values ?? Enumerable.Empty<ValueBinding>())
            if (child != null) foreach (var key in child.Sources()) yield return key;
        if (Fallback != null) foreach (var key in Fallback.Sources()) yield return key;
        if (From != null) foreach (var key in From.Sources()) yield return key;
        if (Kind == "template" && Value.ValueKind == JsonValueKind.String)
            foreach (System.Text.RegularExpressions.Match match in WorkflowDesign.Binding.Matches(Value.GetString()!))
                yield return match.Value[2..^2];
    }

    internal void Check(ValueSchema target, Func<string, ValueSchema> source, string path)
    {
        var propertyAccess = Kind is "has" or "require" or "coalesce" or "safe";
        if (propertyAccess != (Property != null) || (Kind == "coalesce") != (Fallback != null) ||
            (Kind is "literal" or "template") != (Value.ValueKind != JsonValueKind.Undefined) ||
            (Kind == "reference" || propertyAccess) != (Source != null) || (Kind == "object") != (Properties != null) ||
            (Kind == "convert") != (From != null) || (Kind == "convert") != (To != null) || Rounding != null && (To != "integer" || Rounding is not ("exact" or "floor" or "ceiling" or "truncate")))
            throw new InvalidDataException($"{path} · Invalid binding fields.");
        switch (Kind)
        {
            case "has" or "require" or "coalesce" or "safe":
                var fieldSchema = source(Source!).Property(Property!, false) ?? throw ValueSchema.Error(path, "Unknown property.");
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
            case "object" when target.Type == "object":
                if (target.Document.TryGetProperty("enum", out _)) break;
                if (target.Document.TryGetProperty("required", out var required) &&
                    required.EnumerateArray().Any(p => !Properties!.ContainsKey(p.GetString()!)))
                    throw new InvalidDataException($"{path} · Missing required object property.");
                foreach (var (name, field) in Properties!)
                {
                    var property = target.Property(name, false);
                    if (property == null || field == null) throw new InvalidDataException($"{path} · Undeclared object property.");
                    field.Check(property, source, path + "." + name);
                }
                return;
        }
        throw new InvalidDataException($"{path} · {Kind} binding is incompatible with {target.Type}.");
    }

    private static ValueSchema PrimitiveInput(string type) => ValueSchema.Compile(Schema(type));

    internal JsonElement Resolve(Func<string, JsonElement> reference) => Kind switch
    {
        "has" or "require" or "coalesce" or "safe" => ReadProperty(reference),
        "literal" => Value,
        "reference" => reference(Source!),
        "object" => JsonSerializer.SerializeToElement(Properties!.ToDictionary(p => p.Key, p => p.Value.Resolve(reference))),
        "template" => RenderTemplate(reference),
        "convert" when To == "json-text" => JsonSerializer.SerializeToElement(From!.Resolve(reference).GetRawText()),
        "convert" when To == "parse-json" => ParseText(From!.Resolve(reference)),
        "convert" => ConvertNumber(From!.Resolve(reference)),
        _ => throw new InvalidDataException("Unsupported binding.")
    };

    private JsonElement ReadProperty(Func<string, JsonElement> reference)
    {
        var parent = reference(Source!);
        JsonElement field = default;
        bool present = parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(Property!, out field);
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
    internal WorkflowRow Configure(WorkflowRow row, Dictionary<string, string> values)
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
            var value = Resolve(binding, values);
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
        return row;
    }

    private static ValueSchema Range(string type, int minimum, int maximum) =>
        ValueSchema.Compile(JsonSerializer.SerializeToElement(new { type, minimum, maximum }));
    internal static readonly ValueSchema Failure = ValueSchema.Compile(JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new { code = new { type = "string" }, activityId = new { type = "string" }, message = new { type = "string" } },
        required = new[] { "code", "activityId", "message" },
        additionalProperties = false
    }));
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
        if (catalog.SelectedTool(row) is { } tool) return ValueSchema.Compile(tool.OutputSchema);
        if (row.Kind == "Call workflow" && row.Tools is [var key] && catalog.TryCallable(key, out var target))
            return ValueSchema.Compile(JsonSerializer.SerializeToElement(target.Output.Schema()));
        if (catalog.Activities.GetValueOrDefault(row.Kind)?.OutputSchema is { } result) return ValueSchema.Compile(result);
        return row.Kind switch
        {
            "Set variable" => ValueSchema.Compile(Variable(row).Schema),
            "Condition" or "Confirmation" => Primitive("boolean"),
            "Parallel" => Primitive("null"),
            "Text input" when row.ResponseSchema is { } answer => ValueSchema.Compile(answer),
            "Text input" or "Choice" => Primitive("string"),
            "Inference" or "Agent" => row.ResponseSchema is { } schema ? ValueSchema.Compile(schema) : Primitive("string"),
            _ => throw new InvalidDataException("Activity has no typed execution contract.")
        };
    }

    private (string Key, ValueSchema Schema, string[] Path) Source(string source)
    {
        var parts = source.Split('.');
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

    internal JsonElement Resolve(ValueBinding binding, Dictionary<string, string> values) => binding.Resolve(source =>
    {
        var (key, schema, path) = Source(source);
        if (!values.TryGetValue(key, out var serialized)) throw new InvalidDataException($"Uninitialised {key}.");
        var value = JsonSerializer.Deserialize<JsonElement>(serialized);
        schema.Validate(value, key);
        foreach (var part in path) value = value.GetProperty(part);
        return value;
    });

    internal void Check(WorkflowRow row, HashSet<string> available)
    {
        ValueSchema Binding(string key)
        {
            var (id, schema, path) = Source(key);
            if (id != "input" && !available.Contains(id)) throw new InvalidDataException($"{key} is not available on every incoming route.");
            foreach (var part in path) schema = schema.Property(part) ?? throw new InvalidDataException($"Property {key} is missing or optional.");
            return schema;
        }
        foreach (var key in row.Tools ?? [])
            if (row.ToolRevisions?.GetValueOrDefault(key) != catalog.ToolRevision(key)) throw new InvalidDataException("Tool revision changed.");
        if (row.ToolContract is { } pinned && (catalog.PinTool(row) is not { } active ||
            pinned.Binding != active.Binding || pinned.Revision != active.Revision ||
            !JsonElement.DeepEquals(pinned.Input, active.Input) || !JsonElement.DeepEquals(pinned.Output, active.Output)))
            throw new InvalidDataException("Selected tool revision differs from the pinned contract.");
        var output = Output(row);
        if (new[] { row.Provider, row.Model, row.ReasoningEffort }.Any(s => s != null && WorkflowDesign.Binding.IsMatch(s)))
            throw new InvalidDataException("Use an inferenceSettings binding for a dynamic provider, model or reasoning effort.");
        if (row.BoundArguments != null && (row.Tools is not [_] || row.ToolArguments != null))
            throw new InvalidDataException("Legacy boundArguments requires one tool. Use toolArguments for per-tool bindings.");
        if (row.ToolArguments != null && row.ToolArguments.Any(pair => pair.Value == null || !(row.Tools ?? []).Contains(pair.Key)))
            throw new InvalidDataException("Bound arguments must identify a configured tool revision.");
        foreach (var tool in row.Tools ?? [])
        {
            catalog.TryCallable(tool, out var callable);
            if (row.Kind == "Inference" && callable != null && !ValueSchema.Compile(JsonSerializer.SerializeToElement(callable.Output.Schema())).AssignableTo(output))
                throw new InvalidDataException($"Callable {callable.Name} output is incompatible with the Inference response contract.");
            if (row.ArgumentsFor(tool) is not { } bound) continue;
            if (row.Kind is not ("Agent" or "Inference") || callable == null || !callable.Input.ObjectParameters())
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
            if (row.Kind is not ("Agent" or "Inference") || !Settings.TryGetValue(name, out var schema) || binding == null ||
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
        if (row.Kind is "Agent" or "Inference" && row.InferenceSettings is { Count: > 0 } settings)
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
        if (row.ResponseSchema != null && row.Kind is not ("Agent" or "Inference" or "Text input") || row.Schema != null ||
            row.Text.Length > 0 && !WorkflowDesign.Human(row.Kind) || row.Operand != null || row.Routes.Any(r => r.Value != null && !(r.Value == "" && r.To == "$finish" && graph.Rows.Any(n => n.Kind == "Parallel"))))
            throw new InvalidDataException("Choose typed inputs and routes for this workflow.");
        if (row.Kind == "Set variable")
        {
            if (row.Op == "add" && (output.Type is not ("integer" or "number") || output.Nullable || !available.Contains(Variable(row).Key)))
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
        var before = available;
        foreach (var route in row.Routes)
        {
            available = OnOutcome(row, route.Id, before);
            if (route.To != "$finish") { if (route.Return != null) throw new InvalidDataException("Unexpected return binding."); continue; }
            if (route.Value == "" && route.Return == null) continue;
            var result = ValueSchema.Compile(graph.Data!.Result);
            if (route.Return != null) route.Return.Check(result, Binding, "return");
            else if (!(route.Id == "failed" ? Failure : output).AssignableTo(result)) throw new InvalidDataException("Terminal output is incompatible with the workflow result.");
        }
    }

    internal static HashSet<string> OnOutcome(WorkflowRow row, string outcome, HashSet<string> before)
    {
        var next = before.ToHashSet();
        var failure = "failure." + row.Id;
        if (outcome == "failed") { next.Remove(row.Id); next.Add(failure); }
        else
        {
            next.Remove(failure);
            next.Add(row.Id);
            if (row.Kind == "Set variable") next.Add(row.VariableKey());
        }
        return next;
    }

    internal ValueSchema? Input(WorkflowRow row)
    {
        if (catalog.SelectedTool(row) is { } tool) return ValueSchema.Compile(tool.InputSchema);
        if (row.Kind == "Call workflow" && row.Tools is [var key] && catalog.TryCallable(key, out var target))
            return ValueSchema.Compile(JsonSerializer.SerializeToElement(target.Input.Schema()));
        return row.Kind switch
        {
            _ when catalog.Activities.GetValueOrDefault(row.Kind)?.InputSchema is { } input => ValueSchema.Compile(input),
            "Set variable" when row.Op == "add" => Primitive(Output(row).Type),
            "Set variable" => Output(row),
            "Agent" or "Inference" or "Text input" or "Confirmation" or "Choice" => Primitive("string"),
            _ => null
        };
    }
}
