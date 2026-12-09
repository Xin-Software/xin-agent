using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Xin.Agent.Service;

// The editor representation is projected from native Flowchart activities and connections.
public sealed record WorkflowRoute(string Id, string Label, string? To, string? Value = null);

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
    Dictionary<string, string>? Schema = null
);

public sealed record WorkflowDesign(string Id, string Title, string Start, WorkflowRow[] Rows)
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

    public static readonly string[] Kinds = BlockDescriptor.All.Select(b => b.Kind).ToArray();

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

    public string[] Check()
    {
        List<string> errors = [];
        if (
            !Identifier(Id)
            || Title is not { Length: > 0 and <= 256 }
            || Rows is not { Length: > 0 and <= 64 }
        )
            return ["Give the workflow an ID, title and 1–64 blocks."];
        var ids = Rows.Select(r => r.Id).ToHashSet();
        if (ids.Count != Rows.Length || !ids.Contains(Start))
            errors.Add("Choose one entry and use unique block IDs.");
        foreach (var row in Rows)
        {
            void Error(string message) => errors.Add($"{row.Id} · {message}");
            if (
                !Identifier(row.Id)
                || row.Id is "input" or "vars" or "root"
                || !Kinds.Contains(row.Kind)
                || string.IsNullOrWhiteSpace(row.Title)
                || row.Text == null
                || row.Routes == null
            )
            {
                Error("Invalid block ID, type, title or configuration.");
                continue;
            }
            if (
                row.Id == Start
                && (row.Kind is "Agent" or "Inference" || Binding.IsMatch(row.Text))
            )
                Error("Entry requires an upstream value.");
            if (row.Kind is "Agent" or "Inference")
            {
                if (Start != row.Id && !Binding.IsMatch(row.Text))
                    Error("Connect an upstream input in the prompt.");
                if (
                    !Catalog.Supports("agent")
                    || !Catalog.Models.Any(m =>
                        (row.Model == "session.model" || m.Id == row.Model) && ModelAllowed(m, Id)
                    )
                )
                    Error("Model profile unavailable.");
            }
            foreach (var tool in row.Tools ?? [])
                if (row.Kind != "Agent" || !Tools().Contains(tool))
                    Error($"Unavailable tool {tool}.");
            if (
                row.Kind == "Set variable"
                && (!Identifier(row.Variable) || row.Op is not ("set" or "add"))
            )
                Error("Choose a variable and set or add.");
            if (row.Kind == "Condition" && row.Op is not ("equals" or "greater" or "atLeast"))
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
            if (row.Kind == "Condition" && row.Id == Start)
                Error("Condition requires an upstream value.");
            var ports = Ports(row);
            if (
                ports.Length == 0
                || row.Routes.Length > 32
                || row.Routes.Select(r => r.Id).Distinct().Count() != row.Routes.Length
                || ports.Any(p => !row.Routes.Any(r => r.Id == p))
            )
                Error("Missing or duplicate exits.");
            foreach (var route in row.Routes)
                if (
                    !Identifier(route.Id)
                    || string.IsNullOrWhiteSpace(route.Label)
                    || (!ports.Contains(route.Id) && route.Id != "failed")
                    || (route.To != "$finish" && (route.To == null || !ids.Contains(route.To)))
                )
                    Error($"Connect exit {route.Label}.");
            foreach (
                var template in row.Routes.Select(r => r.Value).Append(row.Text).Append(row.Operand)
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
            errors.AddRange(WorkflowConnections.Validate(this));
        return errors.ToArray();
    }

    internal static IEnumerable<string> Tools()
    {
        if (!Catalog.Supports("agent"))
            yield break;
        yield return "service_name";
        if (Catalog.Supports("workspace-agent"))
        {
            yield return "list_files";
            yield return "read_file";
        }
        if (Catalog.Supports("local"))
            yield return "write_file";
        foreach (var resource in Catalog.Resources.Where(r => r.Type == "command"))
            yield return "command:" + resource.Id;
    }

    internal static bool ModelAllowed(ModelChoice m, string id) =>
        m.Workflows.Contains(id)
        || (m.Id is "default" or "review" && m.Workflows.Contains("agent"));

    internal string Native()
    {
        var activities = Rows.Select(row => new
        {
            id = row.Id,
            type = "Xin.WorkflowBlock",
            version = 1,
            settings = new
            {
                typeName = "String",
                expression = new
                {
                    type = "Literal",
                    value = JsonSerializer.Serialize(
                        row with
                        {
                            Routes = row
                                .Routes.Select(r =>
                                    r with
                                    {
                                        To = r.To == "$finish" ? "$finish" : null,
                                    }
                                )
                                .ToArray(),
                        },
                        Json
                    ),
                },
            },
        });
        var connections = Rows.SelectMany(row =>
            row.Routes.Where(r => r.To != "$finish")
                .Select(r => new
                {
                    source = new { activity = row.Id, port = r.Id },
                    target = new { activity = r.To, port = "In" },
                })
        );
        return JsonSerializer.Serialize(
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
    }

    internal static WorkflowDesign Read(JsonElement def)
    {
        var root = def.GetProperty("root");
        Fields.Object(def, "definitionId", "name", "version", "root");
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
                Fields.Object(activity, "id", "type", "version", "settings");
                var settings = activity.GetProperty("settings");
                Fields.Object(settings, "typeName", "expression");
                Fields.Object(settings.GetProperty("expression"), "type", "value");
                if (
                    Fields.Number(activity, "version", 1) != 1
                    || settings.GetProperty("typeName").GetString() != "String"
                )
                    throw new InvalidDataException("Unsupported block settings.");
                if (activity.GetProperty("type").GetString() != "Xin.WorkflowBlock")
                    throw new InvalidDataException("Unsupported graph activity.");
                var expr = activity.GetProperty("settings").GetProperty("expression");
                if (expr.GetProperty("type").GetString() != "Literal")
                    throw new InvalidDataException("Expected literal block settings.");
                var row = JsonSerializer.Deserialize<WorkflowRow>(
                    expr.GetProperty("value").GetString()!,
                    Json
                )!;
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
            rows
        );
        if (used.Count != 0)
            throw new InvalidDataException("Connection refers to an unknown exit.");
        return graph;
    }
}
