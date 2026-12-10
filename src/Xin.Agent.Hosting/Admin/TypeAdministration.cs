using System.Text.Json;
using Xin.Agent.Core;
using Xin.Agent.Tools;
using Microsoft.Data.Sqlite;
using Dapper;

namespace Xin.Agent.Hosting;

internal sealed class TypeAdministration(string state, Catalog catalog)
{
    private string FilePath => Path.Combine(state, "types.json");

    internal TypeRevision[] Read() => PrivateFiles.Check(FilePath)
        ? JsonSerializer.Deserialize<TypeRevision[]>(Skills.ReadFile(FilePath, 1048576), WorkflowDesign.Json)
            ?? throw new InvalidDataException("Invalid type catalogue.")
        : [];

    internal object Manage(string action, JsonElement data, bool administrator)
    {
        if (action is not ("validate" or "register" or "retire")) throw new ApiError(404, "unknown_type_operation");
        if (!administrator && action != "validate") throw new ApiError(403, "operator_required");
        catalog.Secrets.Reject(data.GetRawText());
        using var held = PrivateFiles.Lock(Path.Combine(state, ".types.lock"));
        var revisions = Read().ToList();
        try
        {
            TypeRevision revision;
            if (action == "retire")
            {
                Fields.Object(data, "id");
                var id = Fields.Text(data, "id", 64);
                var index = revisions.FindLastIndex(t => t.Id == id);
                if (index < 0) throw new ApiError(404, "unknown_type");
                revision = revisions[index] with { Retired = true };
                revisions[index] = revision;
            }
            else
            {
                var input = data.Deserialize<NamedType>(WorkflowDesign.Json);
                if (input == null || !WorkflowDesign.Identifier(input.Id) || input.Description is not { Length: <= 512 })
                    throw new InvalidDataException("Invalid type identifier or description.");
                var document = ValueSchema.Compile(input.Schema, NamedTypes.Definitions(revisions)).Document;
                var pins = NamedTypes.Dependencies(revisions, [input.Schema]);
                var prior = revisions.LastOrDefault(t => t.Id == input.Id);
                if (prior is { Retired: false } && JsonElement.DeepEquals(prior.Schema, document) && prior.Description == input.Description && pins.SequenceEqual(prior.Dependencies ?? []))
                    return prior;
                revision = new(input.Id, input.Description, document, (prior?.Revision ?? 0) + 1, false, pins.Length == 0 ? null : pins);
                if (action == "validate") return revision;
                revisions.Add(revision);
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(revisions, WorkflowDesign.Json);
            if (revisions.Count > 256 || bytes.Length > 1048576) throw new InvalidDataException("Type catalogue capacity reached.");
            PrivateFiles.Write(FilePath, bytes);
            catalog.Types = revisions.AsReadOnly();
            return revision;
        }
        catch (InvalidDataException e) { throw new ApiError(422, e.Message); }
    }

    internal string[] References(string id)
    {
        if (!WorkflowDesign.Identifier(id)) throw new InvalidDataException("Invalid type identifier.");
        var prefix = "global:" + id + "@";
        bool Matches(string pin) => pin.StartsWith(prefix, StringComparison.Ordinal);
        SortedSet<string> consumers = new(StringComparer.Ordinal);
        foreach (var type in Read().Where(t => t.Dependencies?.Any(Matches) == true))
            consumers.Add($"global:{type.Id}@{type.Revision}");
        var directory = ToolRegistry.DirectoryPath(state);
        if (Directory.Exists(directory))
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
            {
                using var snapshot = JsonDocument.Parse(Skills.ReadFile(path, 256 * 1024));
                if (snapshot.RootElement.TryGetProperty("TypeDependencies", out var pins) &&
                    pins.EnumerateArray().Any(v => Matches(v.GetString()!)))
                    consumers.Add("tool-snapshot:" + Path.GetFileNameWithoutExtension(path));
            }
        }
        var ledger = Path.Combine(state, "xin.db");
        if (File.Exists(ledger))
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = ledger, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            consumers.UnionWith(db.Query<string>("""
                SELECT 'workflow:' || r.id || '@' || r.version FROM workflow_revisions r
                WHERE EXISTS (SELECT 1 FROM json_each(CASE WHEN json_valid(r.body) THEN r.body END,'$.customProperties.xinTypeDependencies') p WHERE p.value GLOB @pattern)
                UNION SELECT 'draft:' || d.id FROM workflow_drafts d
                WHERE EXISTS (SELECT 1 FROM json_tree(d.design) p WHERE p.key='$ref' AND (p.value=@alias OR p.value GLOB @pattern))
                """, new { pattern = prefix + "*", alias = "global:" + id }));
        }
        return consumers.ToArray();
    }

    private object Remove(string id)
    {
        // Offline removal excludes admissions/publications while this command checks the ledger.
        using var offline = new FileStream(Path.Combine(state, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var held = PrivateFiles.Lock(Path.Combine(state, ".types.lock"));
        var all = Read();
        var latest = all.LastOrDefault(t => t.Id == id) ?? throw new InvalidDataException("Unknown type.");
        if (!latest.Retired || References(id).Length != 0)
            throw new InvalidDataException("Retire the type and inspect its dependencies before removal.");
        PrivateFiles.Write(FilePath, JsonSerializer.SerializeToUtf8Bytes(all.Where(t => t.Id != id), WorkflowDesign.Json));
        return new { removed = id };
    }

    internal static int Command(string state, string[] args)
    {
        PrivateFiles.DirectoryAt(state);
        var service = new TypeAdministration(state, new());
        object result = args switch
        {
            ["types", "list"] => service.Read(),
            ["types", "remove", var id] => service.Remove(id),
            ["types", "dependencies", var id] => service.References(id),
            ["types", "export", var id, var revision] when int.TryParse(revision, out var n) && service.Read().SingleOrDefault(t => t.Id == id && t.Revision == n) is { } t =>
                new NamedType(t.Id, t.Description, t.Schema),
            ["types", "show", var id] => service.Read().Where(t => t.Id == id).ToArray(),
            ["types", "retire", var id] => service.Manage("retire", JsonSerializer.SerializeToElement(new { id }), true),
            ["types", "register" or "validate", var path] => service.Manage(args[1],
                JsonSerializer.Deserialize<JsonElement>(Skills.ReadFile(path, 32768)), true),
            _ => throw new InvalidDataException("Use types list, show ID, validate FILE, register FILE or retire ID.")
        };
        Console.WriteLine(JsonSerializer.Serialize(result, WorkflowDesign.Json));
        return 0;
    }
}
