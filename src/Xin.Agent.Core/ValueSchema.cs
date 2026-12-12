using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Xin.Agent.Core;

/// <summary>A resolved, bounded schema. References can only select supplied schema documents.</summary>
public sealed class ValueSchema
{
    public const long MaximumInteger = 9007199254740991;
    public JsonElement Document { get; }
    public string Type { get; }
    public bool Nullable { get; }
    public JsonElement ProviderSchema()
    {
        var node = JsonNode.Parse(Type == "context" ? ContextContract.Structure.GetRawText() : Document.GetRawText())!.AsObject();
        if (Type == "context" && Nullable) node["type"] = new JsonArray("object", "null");
        if (node["properties"] is JsonObject fields)
            foreach (var (name, child) in properties) fields[name] = JsonNode.Parse(child.ProviderSchema().GetRawText());
        if (items != null) node["items"] = JsonNode.Parse(items.ProviderSchema().GetRawText());
        return JsonSerializer.SerializeToElement(node);
    }
    public bool ContainsContext => Type == "context" || properties.Values.Any(p => p.ContainsContext) || items?.ContainsContext == true;
    public int MaximumBytes => ContainsContext ? 131072 : 16384;
    private readonly Dictionary<string, ValueSchema> properties = new(StringComparer.Ordinal);
    private readonly HashSet<string> required = new(StringComparer.Ordinal);
    private readonly ValueSchema? items;
    private readonly bool additional;
    private readonly JsonElement[]? choices;
    private readonly decimal minimum, maximum;
    private readonly int maxLength, maxItems;

    internal static InvalidDataException Error(string path, string message) => new($"{path} · {message}") { Data = { ["xin.value"] = true } };

    private static readonly Dictionary<string, ValueSchema> cache = new(StringComparer.Ordinal);
    private static readonly Queue<string> insertionOrder = new();

    public static ValueSchema Compile(JsonElement document, IReadOnlyDictionary<string, JsonElement>? definitions = null)
    {
        int nodes = 0, bytes = 0;
        if (document.ValueKind != JsonValueKind.Object) throw Error("$", "Expected schema object.");
        var key = definitions == null ? document.GetRawText() : null;
        if (key == null || key.Length > 8192) return new(document, definitions, "$", 0, ref nodes, ref bytes, []);
        lock (cache) if (cache.TryGetValue(key, out var prior)) return prior;
        var compiled = new ValueSchema(document, null, "$", 0, ref nodes, ref bytes, []);
        lock (cache)
        {
            if (cache.TryAdd(key, compiled))
            {
                insertionOrder.Enqueue(key);
                if (insertionOrder.Count > 128) cache.Remove(insertionOrder.Dequeue());
            }
        }
        return compiled;
    }

    private ValueSchema(JsonElement schema, IReadOnlyDictionary<string, JsonElement>? definitions, string path,
        int depth, ref int nodes, ref int bytes, HashSet<string> resolving)
    {
        List<string> followed = [];
        while (true)
        {
            if (depth > 12 || ++nodes > 256 || schema.ValueKind != JsonValueKind.Object)
                throw Error(path, "Expected a bounded schema object.");
            bytes += Encoding.UTF8.GetByteCount(schema.GetRawText());
            if (bytes > 131072) throw Error(path, "Schema size limit exceeded.");
            if (!schema.TryGetProperty("$ref", out var reference)) break;
            var key = reference.ValueKind == JsonValueKind.String ? reference.GetString()! : "";
            if (schema.EnumerateObject().Count() != 1 || definitions == null ||
                !(key.StartsWith("local:", StringComparison.Ordinal) || key.StartsWith("global:", StringComparison.Ordinal)) ||
                !definitions.TryGetValue(key, out schema) || !resolving.Add(key))
                throw Error(path, "Unresolved, recursive or invalid type reference.");
            followed.Add(key);
            depth++;
        }
        if (!schema.TryGetProperty("type", out var type)) throw Error(path, "Missing type.");
        string[] kinds = type.ValueKind switch
        {
            JsonValueKind.String => [type.GetString()!],
            JsonValueKind.Array => type.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : "").ToArray(),
            _ => []
        };
        if (kinds.Length is < 1 or > 2 || kinds.Distinct().Count() != kinds.Length ||
            (kinds.Length == 2 && !kinds.Contains("null"))) throw Error(path, "Unsupported type union.");
        Type = kinds.FirstOrDefault(t => t != "null") ?? "null";
        Nullable = kinds.Contains("null");
        string[] specific = Type switch
        {
            "object" => ["properties", "required", "additionalProperties"],
            "array" => ["items", "maxItems"],
            "integer" or "number" => ["minimum", "maximum"],
            "string" => ["maxLength"],
            "boolean" or "null" or "context" => [],
            _ => throw Error(path, "Unsupported type.")
        };
        HashSet<string> seen = [];
        foreach (var field in schema.EnumerateObject())
            if (!seen.Add(field.Name) || (field.Name is not ("type" or "enum" or "description") && !specific.Contains(field.Name)))
                throw Error(path, "Unsupported or duplicate schema keyword.");
        if (schema.TryGetProperty("description", out var description) && description.ValueKind != JsonValueKind.String)
            throw Error(path, "Expected a text description.");
        var projected = JsonNode.Parse(schema.GetRawText())!.AsObject();
        if (Type == "context")
        {
            var structure = Compile(ContextContract.Structure);
            foreach (var property in structure.properties) properties.Add(property.Key, property.Value);
            required.UnionWith(structure.required);
        }
        decimal Bound(string name, decimal fallback) =>
            !schema.TryGetProperty(name, out var v) ? fallback : Numeric(v, out var n) ? n : throw Error(path, $"Invalid {name}.");
        minimum = Bound("minimum", -MaximumInteger);
        maximum = Bound("maximum", MaximumInteger);
        int Limit(string key, int cap)
        {
            var limit = Bound(key, cap);
            return limit >= 0 && limit <= cap && decimal.Truncate(limit) == limit ? (int)limit : throw Error(path, $"Invalid {key}.");
        }
        maxLength = Limit("maxLength", 8192);
        maxItems = Limit("maxItems", 256);
        if (minimum > maximum) throw Error(path, "Inverted numeric range.");
        additional = !schema.TryGetProperty("additionalProperties", out var ap) || ap.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Error(path, "Expected boolean additionalProperties.")
        };
        if (schema.TryGetProperty("properties", out var props))
        {
            if (props.ValueKind != JsonValueKind.Object) throw Error(path, "Expected properties object.");
            var fields = new JsonObject();
            foreach (var p in props.EnumerateObject())
            {
                if (!WorkflowDesign.Identifier(p.Name) || properties.ContainsKey(p.Name) || properties.Count >= 64)
                    throw Error(path, "Invalid or duplicate property.");
                var child = new ValueSchema(p.Value, definitions, path + "." + p.Name, depth + 1, ref nodes, ref bytes, resolving);
                properties.Add(p.Name, child);
                fields[p.Name] = JsonNode.Parse(child.Document.GetRawText());
            }
            projected["properties"] = fields;
        }
        if (schema.TryGetProperty("required", out var req))
        {
            if (req.ValueKind != JsonValueKind.Array || req.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String ||
                !properties.ContainsKey(x.GetString()!) || !required.Add(x.GetString()!))) throw Error(path, "Invalid required property.");
        }
        if (Type == "array")
        {
            if (!schema.TryGetProperty("items", out var element)) throw Error(path, "Missing array item type.");
            items = new(element, definitions, path + "[]", depth + 1, ref nodes, ref bytes, resolving);
            projected["items"] = JsonNode.Parse(items.Document.GetRawText());
        }
        if (Type == "context" && schema.TryGetProperty("enum", out _)) throw Error(path, "Context enumeration is unsupported.");
        if (schema.TryGetProperty("enum", out var values))
        {
            if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() is < 1 or > 64)
                throw Error(path, "Invalid enum.");
            var entries = values.EnumerateArray().Select(x => x.Clone()).ToArray();
            for (int i = 0; i < entries.Length; i++)
            {
                Validate(entries[i], path);
                if (entries.Take(i).Any(x => JsonElement.DeepEquals(x, entries[i]))) throw Error(path, "Duplicate enum value.");
            }
            choices = entries;
        }
        Document = JsonSerializer.SerializeToElement(projected);
        foreach (var key in followed) resolving.Remove(key);
    }

    internal static bool Numeric(JsonElement value, out decimal result)
    {
        result = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out result) &&
            result is >= -MaximumInteger and <= MaximumInteger && JsonElement.DeepEquals(value, JsonSerializer.SerializeToElement(result)) &&
            decimal.TryParse(((double)result).ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var roundTrip) && roundTrip == result;
    }

    public ValueSchema? Property(string name, bool guaranteed = true) =>
        Type == "array" && !guaranteed && int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
            index.ToString(CultureInfo.InvariantCulture) == name && index >= 0 && index < maxItems ? items :
        (!guaranteed || (!Nullable && required.Contains(name))) ? properties.GetValueOrDefault(name) : null;

    public void Validate(JsonElement value, string path = "$")
    {
        if (value.ValueKind == JsonValueKind.Undefined || Encoding.UTF8.GetByteCount(value.GetRawText()) > MaximumBytes)
            throw Error(path, "Missing or oversized value.");
        ValidateNode(value, path);
    }

    internal void ValidateStructure(JsonElement value) => ValidateNode(value, "$context");

    private void ValidateNode(JsonElement value, string path)
    {
        if (Type == "context" && value.ValueKind != JsonValueKind.Null)
        {
            ContextContract.Validate(value);
            return;
        }
        var valid = value.ValueKind == JsonValueKind.Null ? Nullable : Type switch
        {
            "integer" or "number" => Numeric(value, out var n) && n >= minimum && n <= maximum &&
                (Type == "number" || decimal.Truncate(n) == n),
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "string" => value.ValueKind == JsonValueKind.String && value.GetString()!.EnumerateRunes().Count() <= maxLength,
            "array" => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= maxItems,
            "object" => value.ValueKind == JsonValueKind.Object,
            _ => false
        };
        if (!valid || choices != null && !choices.Any(c => JsonElement.DeepEquals(c, value)))
            throw Error(path, $"Expected {Type} within its declared constraints, received {value.ValueKind}.");
        if (value.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> seen = [];
            foreach (var field in value.EnumerateObject())
            {
                if (!seen.Add(field.Name) || seen.Count > 64) throw Error(path, "Duplicate or excess property.");
                if (properties.TryGetValue(field.Name, out var child)) child.ValidateNode(field.Value, path + "." + field.Name);
                else if (!additional) throw Error(path, "Unexpected property.");
                else ValidateExtra(field.Value, path, 1);
            }
            foreach (var name in required)
                if (!seen.Contains(name)) throw Error(path + "." + name, "Missing required property.");
        }
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) items!.ValidateNode(item, path + "[]");
    }

    internal static void ValidateLogicalJson(JsonElement value) => ValidateExtra(value, "$", 0);

    private static void ValidateExtra(JsonElement value, string path, int depth)
    {
        if (depth > 12 || value.ValueKind == JsonValueKind.Number && !Numeric(value, out _) ||
            value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 256)
            throw Error(path, "Additional property exceeds value limits.");
        if (value.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> names = [];
            foreach (var field in value.EnumerateObject())
            {
                if (!names.Add(field.Name) || names.Count > 64) throw Error(path, "Duplicate or excess property.");
                ValidateExtra(field.Value, path, depth + 1);
            }
        }
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var child in value.EnumerateArray()) ValidateExtra(child, path, depth + 1);
    }

    internal bool AcceptsNull() => Nullable && (choices == null || choices.Any(c => c.ValueKind == JsonValueKind.Null));
    internal bool NonNullAssignableTo(ValueSchema destination) => AssignableTo(destination, true);
    public bool AssignableTo(ValueSchema destination) => AssignableTo(destination, false);

    private bool AssignableTo(ValueSchema destination, bool nonNull)
    {
        if (choices != null)
        {
            try { foreach (var entry in choices) if (!nonNull || entry.ValueKind != JsonValueKind.Null) destination.Validate(entry); return true; }
            catch (InvalidDataException) { return false; }
        }
        if (nonNull && Type == "null") return true;
        if (!nonNull && Nullable && !destination.Nullable || destination.choices != null) return false;
        if (Type == "null") return destination.Nullable;
        if (Type != destination.Type && !(Type == "integer" && destination.Type == "number")) return false;
        if (minimum < destination.minimum || maximum > destination.maximum ||
            maxLength > destination.maxLength || maxItems > destination.maxItems) return false;
        if (items != null && !items.AssignableTo(destination.items!)) return false;
        if (Type != "object") return true;
        if (!destination.required.IsSubsetOf(required) || additional && !destination.additional) return false;
        foreach (var (name, target) in destination.properties)
        {
            if (properties.TryGetValue(name, out var source))
            {
                if (!source.AssignableTo(target)) return false;
            }
            else if (additional) return false;
        }
        return properties.All(p => destination.properties.ContainsKey(p.Key) ||
            destination.additional && p.Value.FitsExtra(1));
    }

    private bool FitsExtra(int depth)
    {
        if (depth > 12) return false;
        if (Type == "array") return items!.FitsExtra(depth + 1);
        if (Type == "object") return !additional && properties.Values.All(p => p.FitsExtra(depth + 1));
        return true;
    }
}
