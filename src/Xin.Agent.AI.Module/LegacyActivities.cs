using System.Text.Json;
using Xin.Agent.Service;

namespace Xin.Agent.AI;

internal static class LegacyActivities
{
    internal static void Register(Catalog catalog)
    {
        foreach (var type in new[] { "Xin.ProposeTool", "Xin.ExecuteTool", "Xin.CompleteTool" })
            catalog.RegisterLegacyActivity(type, node => Fields.Object(node, "id", "version", "type"));
        catalog.RegisterLegacyActivity("Xin.Agent", node => Validate(catalog, node, "Xin.Agent"),
            node => !node.TryGetProperty("modelAlias", out _), ConvertAgent);
        catalog.RegisterLegacyActivity("Xin.Inference", node => Validate(catalog, node, "Xin.Inference"));
    }

    private static WorkflowDesign ConvertAgent(string id, JsonElement definition)
    {
        var root = definition.GetProperty("root");
        string? Literal(string field) =>
            root.TryGetProperty(field, out var input)
                ? input.GetProperty("expression").GetProperty("value").GetString()
                : null;
        var tools = new List<string>();
        if (Literal("commandName") is { } command)
            tools.Add("command:" + command);
        else
            tools.Add("service_name");
        if (Literal("workspaceAccess") is { } access)
        {
            tools.Add("list_files");
            tools.Add("read_file");
            if (access == "write")
                tools.Add("write_file");
        }
        return new WorkflowDesign(
            id,
            definition.TryGetProperty("name", out var name) ? name.GetString() ?? id : id,
            "message",
            [
                new(
                    "message",
                    "Message",
                    "Text input",
                    "Message this session",
                    [new("done", "Done", "agent")]
                ),
                new(
                    "agent",
                    "Agent",
                    "Agent",
                    "{{message.answer}}",
                    [new("done", "Done", "$finish")],
                    Literal("modelAlias") ?? "session.model",
                    tools.ToArray(),
                    History: true
                ),
            ]
        );
    }

    private static void Validate(Catalog catalog, JsonElement node, string type)
    {
        if (type == "Xin.Agent") Fields.Object(node, "id", "version", "type", "modelAlias", "commandName", "workspaceAccess");
        else Fields.Object(node, "id", "version", "type", "modelAlias");
        if (node.TryGetProperty("workspaceAccess", out var access))
        {
            Fields.Object(access, "typeName", "expression");
            var expr = access.GetProperty("expression");
            Fields.Object(expr, "type", "value");
            var grant = Fields.Text(expr, "value", 16);
            if (!catalog.Supports("workspace-agent") || Fields.Text(access, "typeName", 32) != "String" ||
                Fields.Text(expr, "type", 32) != "Literal" || grant is not ("read" or "write") ||
                grant == "write" && !catalog.Supports("local")) throw new InvalidDataException("Invalid workspace tool grant");
        }
        foreach (var (property, resourceType) in new[] { ("modelAlias", "model"), ("commandName", "command") })
        {
            if (!node.TryGetProperty(property, out var input)) continue;
            Fields.Object(input, "typeName", "expression");
            var expression = input.GetProperty("expression");
            Fields.Object(expression, "type", "value");
            var value = Fields.Text(expression, "value", 64);
            if (Fields.Text(input, "typeName", 32) != "String" || Fields.Text(expression, "type", 32) != "Literal" ||
                !catalog.Resources.Any(r => r.Type == resourceType && r.Id == value))
                throw new InvalidDataException("Unknown activity resource grant");
        }
    }
}
