using System.Text.Json;

namespace Xin.Agent.Core;

public sealed record NamedType(string Id, string Description, JsonElement Schema);
public sealed record TypeRevision(string Id, string Description, JsonElement Schema, int Revision, bool Retired,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string[]? Dependencies = null);

public static class NamedTypes
{
    public static string[] Dependencies(IReadOnlyList<TypeRevision> revisions, IEnumerable<JsonElement> schemas)
    {
        SortedSet<string> pins = new(StringComparer.Ordinal);
        void Visit(JsonElement schema)
        {
            if (schema.ValueKind != JsonValueKind.Object) return;
            if (schema.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String &&
                reference.GetString() is { } key && key.StartsWith("global:", StringComparison.Ordinal))
            {
                var resolved = revisions.Where(t => key == $"global:{t.Id}@{t.Revision}" || key == "global:" + t.Id).MaxBy(t => t.Revision);
                if (resolved == null) throw new InvalidDataException("Unresolved global type reference.");
                pins.Add($"global:{resolved.Id}@{resolved.Revision}");
                pins.UnionWith(resolved.Dependencies ?? []);
            }
            if (schema.TryGetProperty("properties", out var fields) && fields.ValueKind == JsonValueKind.Object)
                foreach (var field in fields.EnumerateObject()) Visit(field.Value);
            if (schema.TryGetProperty("items", out var item)) Visit(item);
        }
        foreach (var schema in schemas) Visit(schema);
        return pins.ToArray();
    }

    public static Dictionary<string, JsonElement> Definitions(IEnumerable<TypeRevision> revisions,
        Dictionary<string, JsonElement>? local = null)
    {
        Dictionary<string, JsonElement> definitions = new(StringComparer.Ordinal);
        foreach (var group in revisions.GroupBy(t => t.Id))
        {
            foreach (var type in group) definitions.Add($"global:{type.Id}@{type.Revision}", type.Schema);
            var latest = group.MaxBy(t => t.Revision)!;
            if (!latest.Retired) definitions.Add($"global:{latest.Id}", latest.Schema);
        }
        if (local?.Count > 32) throw new InvalidDataException("Local type limit exceeded.");
        foreach (var (name, schema) in local ?? [])
        {
            if (!WorkflowDesign.Identifier(name)) throw new InvalidDataException("Invalid local type identifier.");
            definitions.Add("local:" + name, schema);
        }
        return definitions;
    }
}
