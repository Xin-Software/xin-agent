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
    string? Source = null, Dictionary<string, ValueBinding>? Properties = null, ValueBinding? From = null, string? To = null, string? Rounding = null)
{
    private static JsonElement Schema(string type) => JsonSerializer.SerializeToElement(new { type });
    internal IEnumerable<string> Sources()
    {
        if (Source != null) yield return Source;
        foreach (var child in Properties?.Values ?? Enumerable.Empty<ValueBinding>())
            if (child != null) foreach (var key in child.Sources()) yield return key;
        if (From != null) foreach (var key in From.Sources()) yield return key;
        if (Kind == "template" && Value.ValueKind == JsonValueKind.String)
            foreach (System.Text.RegularExpressions.Match match in WorkflowDesign.Binding.Matches(Value.GetString()!))
                yield return match.Value[2..^2];
    }

    internal void Check(ValueSchema target, Func<string, ValueSchema> source, string path)
    {
        if ((Kind is "literal" or "template") != (Value.ValueKind != JsonValueKind.Undefined) ||
            (Kind == "reference") != (Source != null) || (Kind == "object") != (Properties != null) ||
            (Kind == "convert") != (From != null) || (Kind == "convert") != (To != null) || Rounding != null && (To != "integer" || Rounding is not ("exact" or "floor" or "ceiling" or "truncate")))
            throw new InvalidDataException($"{path} · Invalid binding fields.");
        switch (Kind)
        {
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
        "literal" => Value,
        "reference" => reference(Source!),
        "object" => JsonSerializer.SerializeToElement(Properties!.ToDictionary(p => p.Key, p => p.Value.Resolve(reference))),
        "template" => RenderTemplate(reference),
        "convert" when To == "json-text" => JsonSerializer.SerializeToElement(From!.Resolve(reference).GetRawText()),
        "convert" when To == "parse-json" => ParseText(From!.Resolve(reference)),
        "convert" => ConvertNumber(From!.Resolve(reference)),
        _ => throw new InvalidDataException("Unsupported binding.")
    };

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

    private static JsonElement ParseText(JsonElement text)
    {
        try { return JsonSerializer.Deserialize<JsonElement>(text.GetString()!); }
        catch (JsonException) { throw ValueSchema.Error("conversion", "Text is not a valid JSON value."); }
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
                _ => throw ValueSchema.Error("conversion", "Number cannot be converted exactly to integer.")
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
        throw ValueSchema.Error("conversion", $"Cannot convert text to {To}.");
    }
}

internal sealed class TypedWorkflow(WorkflowDesign graph, Catalog catalog)
{
    internal static ValueSchema Primitive(string type) => ValueSchema.Compile(JsonSerializer.SerializeToElement(new { type }));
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
            throw new InvalidDataException("Select fixed inference settings in a typed workflow.");
        if (WorkflowDesign.Human(row.Kind) && WorkflowDesign.Binding.IsMatch(row.Text))
            throw new InvalidDataException("Use a literal question in a typed human activity.");
        if (row.ResponseSchema != null && row.Kind is not ("Agent" or "Inference" or "Text input") || row.Schema != null ||
            row.Text.Length > 0 && !WorkflowDesign.Human(row.Kind) || row.Operand != null || row.Routes.Any(r => r.Value != null && !(r.Value == "" && r.To == "$finish" && graph.Rows.Any(n => n.Kind == "Parallel")) || r.Id == "failed"))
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
            if (left.Type is "object" or "array" || row.Op != "equals" && (left.Type is not ("integer" or "number") || left.Nullable))
                throw new InvalidDataException("Unsupported comparison for the selected type.");
            row.Value.Check(left, Binding, "left");
            (row.Right ?? throw new InvalidDataException("Missing right operand.")).Check(left, Binding, "right");
        }
        else
        {
            if (row.Right != null) throw new InvalidDataException("Unexpected comparison operand.");
            var input = Input(row);
            if (input != null) (row.Value ?? throw new InvalidDataException("Missing activity input.")).Check(input, Binding, "input");
            else if (row.Value != null) throw new InvalidDataException("Unexpected activity input.");
        }
        var after = new HashSet<string>(available) { row.Id };
        if (row.Kind == "Set variable") after.Add(Variable(row).Key);
        available = after;
        foreach (var route in row.Routes)
        {
            if (route.To != "$finish") { if (route.Return != null) throw new InvalidDataException("Unexpected return binding."); continue; }
            if (route.Value == "" && route.Return == null) continue;
            var result = ValueSchema.Compile(graph.Data!.Result);
            if (route.Return != null) route.Return.Check(result, Binding, "return");
            else if (!output.AssignableTo(result)) throw new InvalidDataException("Terminal output is incompatible with the workflow result.");
        }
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
            "Agent" or "Inference" => Primitive("string"),
            _ => null
        };
    }
}
