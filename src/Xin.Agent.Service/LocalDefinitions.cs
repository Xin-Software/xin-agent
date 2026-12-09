using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Xin.Agent.Service;

internal static class LocalDefinitions
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Activity, string Kind)> gates = new();
    internal static (string Activity, string Kind)? Gate(string version) => gates.TryGetValue(version, out var gate) ? gate : null;
    internal static void ValidateLegacy(JsonElement definition, string version)
    {
        Fields.Object(definition, "id", "definitionId", "name", "version", "root");
        var wait = new List<(string Activity, string Kind)>();
        Validate(definition.GetProperty("root"), [], 0, wait);
        if (wait.Count == 1) gates[version] = wait[0];
    }

    private static void Validate(JsonElement node, HashSet<string> ids, int depth, List<(string Activity, string Kind)> waits)
    {
        if (depth > 8 || ids.Count >= 64) throw new InvalidDataException("Workflow exceeds activity limits");
        var id = Fields.Text(node, "id", 64);
        if (string.IsNullOrEmpty(id) || !ids.Add(id) || Fields.Number(node, "version", 1) != 1)
            throw new InvalidDataException("Invalid activity identity");
        var type = Fields.Text(node, "type", 64);
        if (type is "Elsa.Sequence" or "Elsa.Parallel")
        {
            Fields.Object(node, "id", "version", "type", "activities");
            foreach (var child in node.GetProperty("activities").EnumerateArray()) Validate(child, ids, depth + 1, waits);
            return;
        }
        if (Catalog.Supports("agent") && type is "Xin.Agent" or "Xin.Inference")
        {
            if (type == "Xin.Agent") Fields.Object(node, "id", "version", "type", "modelAlias", "commandName", "workspaceAccess");
            else Fields.Object(node, "id", "version", "type", "modelAlias");
            if (node.TryGetProperty("workspaceAccess", out var access))
            {
                Fields.Object(access, "typeName", "expression");
                var expr = access.GetProperty("expression");
                Fields.Object(expr, "type", "value");
                var grant = Fields.Text(expr, "value", 16);
                if (!Catalog.Supports("workspace-agent") || Fields.Text(access, "typeName", 32) != "String" ||
                    Fields.Text(expr, "type", 32) != "Literal" || grant is not ("read" or "write") ||
                    grant == "write" && !Catalog.Supports("local")) throw new InvalidDataException("Invalid workspace tool grant");
            }
            foreach (var (property, resourceType) in new[] { ("modelAlias", "model"), ("commandName", "command") })
            {
                if (!node.TryGetProperty(property, out var input)) continue;
                Fields.Object(input, "typeName", "expression");
                var expression = input.GetProperty("expression");
                Fields.Object(expression, "type", "value");
                var value = Fields.Text(expression, "value", 64);
                if (Fields.Text(input, "typeName", 32) != "String" || Fields.Text(expression, "type", 32) != "Literal" ||
                    !Catalog.Resources.Any(r => r.Type == resourceType && r.Id == value))
                    throw new InvalidDataException("Unknown activity resource grant");
            }
            return;
        }
        if (type == "Elsa.Event")
        {
            Fields.Object(node, "id", "type", "version", "eventName");
            var name = node.GetProperty("eventName");
            Fields.Object(name, "typeName", "expression");
            var expression = name.GetProperty("expression");
            Fields.Object(expression, "type", "value");
            var kind = Fields.Text(expression, "value", 32) switch
            {
                "xin.confirm" => "confirm",
                "xin.choice" => "choice",
                "xin.text" => "text",
                "xin.structured" => "structured",
                _ => null
            };
            if (waits.Count != 0 || kind == null || Fields.Text(name, "typeName", 32) != "String" ||
                Fields.Text(expression, "type", 32) != "Literal") throw new InvalidDataException("Unsupported interaction gate");
            waits.Add((id, kind));
            return;
        }
        if (type == "Xin.Inspect")
        {
            Fields.Object(node, "id", "version", "type", "section");
            var input = node.GetProperty("section");
            Fields.Object(input, "typeName", "expression");
            var expression = input.GetProperty("expression");
            Fields.Object(expression, "type", "value");
            if (Fields.Text(input, "typeName", 32) != "String" || Fields.Text(expression, "type", 32) != "Literal" ||
                Fields.Text(expression, "value", 32) is not ("usage" or "budget" or "tools" or "metrics" or "trace" or "history"))
                throw new InvalidDataException("Invalid evidence section");
            return;
        }
        Fields.Object(node, "id", "version", "type");
        if (type is "Xin.Echo" or "Xin.ReadSkill" or "Xin.ReadEvidence") return;
        if (Catalog.Supports("agent") && type is ("Xin.Agent" or "Xin.Inference" or "Xin.ProposeTool" or "Xin.ExecuteTool" or "Xin.CompleteTool")) return;
        throw new InvalidDataException($"Unregistered activity {type}");
    }
}
