using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Models;

namespace Xin.Agent.Service;

public sealed class WorkflowLibrary(
    IServiceScopeFactory scopes,
    RunStore store,
    WorkflowDirectory location
) : BackgroundService
{
    private readonly SemaphoreSlim changes = new(1);
    private static readonly ConcurrentDictionary<string, WorkflowDesign> graphs = new();
    private static readonly ConcurrentDictionary<string, string> bodies = new();
    private Dictionary<string, string> diagnostics = [];
    private HashSet<string> invalidIds = [];
    private readonly Dictionary<string, string> scanned = [];

    internal static bool Known(string version) => bodies.ContainsKey(version);

    internal static readonly ConcurrentDictionary<string, bool> LegacySessionModels = new();

    internal static WorkflowDesign? DesignFor(string? version) =>
        version == null ? null : graphs.GetValueOrDefault(version);

    internal static object? Entry(string? version) =>
        DesignFor(version) is { } graph
            ? new
            {
                graph.Entry.Kind,
                graph.Entry.Title,
                graph.Entry.Text,
                options = graph
                    .Entry.Routes.Where(r => r.Id != "failed")
                    .Select(r => new { r.Id, r.Label }),
            }
            : null;

    private static string Hash(string body) =>
        "local-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));

    private static string Id(JsonElement p) =>
        Fields.Text(p, "id", 64) is { } id && WorkflowDesign.Identifier(id)
            ? id
            : throw new ApiError(422, "invalid_workflow_id");

    private static bool DefinitionError(Exception e) =>
        e
            is JsonException
                or ApiError
                or InvalidDataException
                or KeyNotFoundException
                or InvalidOperationException
                or ArgumentException
                or IOException
                or UnauthorizedAccessException
                or NullReferenceException;

    private volatile bool initialized;

    public async Task Initialize()
    {
        Directory.CreateDirectory(location.Directory);
        Skills.CheckPath(location.Directory);
        foreach (var rev in store.Revisions())
        {
            try
            {
                Prepare(rev.Body, rev.Version);
            }
            catch (Exception e) when (DefinitionError(e))
            {
                continue;
            }
        }
        foreach (var file in store.Files())
            if (Path.GetDirectoryName(file.Path) != Path.TrimEndingDirectorySeparator(location.Directory)) store.RemoveFile(file.Id);
            else if (Known(file.Version)) Catalog.Active[file.Id] = file.Version;
        await Refresh();
        store.PinOlderSessions();
        initialized = true;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (!initialized)
                continue;
            await changes.WaitAsync(ct);
            try
            {
                await Refresh();
            }
            catch (Exception e) when (DefinitionError(e))
            {
                diagnostics[location.Directory] = e.Message;
            }
            finally
            {
                changes.Release();
            }
        }
    }

    private static string Prepare(string body, string version)
    {
        using var doc = JsonDocument.Parse(body);
        var def = doc.RootElement;
        var id = Fields.Text(def, "definitionId", 64);
        if (!WorkflowDesign.Identifier(id))
            throw new InvalidDataException("Invalid workflow ID.");
        if (def.GetProperty("root").GetProperty("type").GetString() == "Elsa.Flowchart")
        {
            var graph = WorkflowDesign.Read(def);
            var errors = graph.Check();
            if (errors.Length > 0)
                throw new InvalidDataException(string.Join("\n", errors));
            graphs[version] = graph;
        }
        else
        {
            LocalDefinitions.ValidateLegacy(def, version);
            var root = def.GetProperty("root");
            if (
                root.GetProperty("type").GetString() == "Xin.Agent"
                && !root.TryGetProperty("modelAlias", out _)
            )
                LegacySessionModels[version] = true;
        }
        bodies[version] = body;
        return id!;
    }

    private async Task Import(string body, string version)
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        if (
            await services
                .GetRequiredService<IWorkflowDefinitionStore>()
                .FindAsync(new WorkflowDefinitionFilter { Id = version }) != null
        )
            return;
        var native = JsonNode.Parse(body)!.AsObject();
        native["id"] = version;
        native["definitionId"] = version;
        native["version"] = 1;
        var model = services
            .GetRequiredService<IActivitySerializer>()
            .Deserialize<WorkflowDefinitionModel>(native.ToJsonString());
        var imported = await services
            .GetRequiredService<IWorkflowDefinitionImporter>()
            .ImportAsync(new SaveWorkflowDefinitionRequest { Model = model, Publish = true });
        if (!imported.Succeeded || imported.WorkflowDefinition.Id != version)
            throw new InvalidDataException("Elsa could not import definition.");
    }

    private async Task Refresh()
    {
        Directory.CreateDirectory(location.Directory);
        Skills.CheckPath(location.Directory);
        var entries = new Dictionary<string, List<DefinitionFile>>();
        var paths = Directory.GetFiles(location.Directory, "*.json").Order().ToArray();
        var errors = new Dictionary<string, string>();
        if (paths.Length > 256)
            throw new InvalidDataException("Too many workflow files.");
        foreach (var path in paths)
        {
            try
            {
                var body = new UTF8Encoding(false, true).GetString(Skills.ReadFile(path, 32768));
                using var doc = JsonDocument.Parse(body);
                var id =
                    Fields.Text(doc.RootElement, "definitionId", 64)
                    ?? throw new InvalidDataException("Missing definitionId.");
                if (!entries.TryGetValue(id, out var list))
                    entries[id] = list = [];
                list.Add(new(id, Hash(body), body, path));
            }
            catch (Exception e) when (DefinitionError(e))
            {
                errors[path] = e.Message;
            }
        }
        var files = store.Files();
        foreach (var (id, list) in entries)
        {
            if (list.Count > 1)
            {
                foreach (var conflict in list)
                    errors[conflict.Path] =
                        $"Duplicate workflow {id}: {string.Join(", ", list.Select(f => Path.GetFileName(f.Path)))}";
                continue;
            }
            var file = list[0];
            if (
                scanned.GetValueOrDefault(file.Path) == file.Version
                && Catalog.Active.GetValueOrDefault(id) == file.Version
            )
                continue;
            try
            {
                Prepare(file.Body, file.Version);
                await Import(file.Body, file.Version);
                if (!files.Contains(file))
                    store.RecordDefinition(file, true);
                Catalog.Active[id] = file.Version;
                scanned[file.Path] = file.Version;
            }
            catch (Exception e) when (DefinitionError(e))
            {
                errors[file.Path] = e.Message;
            }
        }
        foreach (var file in files)
            if (!entries.ContainsKey(file.Id) && !errors.ContainsKey(file.Path))
            {
                Catalog.Active.TryRemove(file.Id, out _);
                scanned.Remove(file.Path);
                store.RemoveFile(file.Id);
            }
        invalidIds = entries.Where(pair => pair.Value.Any(f => errors.ContainsKey(f.Path))).Select(pair => pair.Key).ToHashSet();
        diagnostics = errors;
    }

    private static WorkflowDesign? ConvertAgent(string id, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement.GetProperty("root");
        if (root.GetProperty("type").GetString() != "Xin.Agent")
            return null;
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
            doc.RootElement.TryGetProperty("name", out var name) ? name.GetString() ?? id : id,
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

    private static object? Projection(string? version) => DesignFor(version) is { } g ? g : null;

    public async Task<object> Manage(string action, JsonElement p)
    {
        await changes.WaitAsync();
        try
        {
            await Refresh();
            if (action == "list")
                return new
                {
                    workflows = Catalog.Names.Concat(store.DraftIds()).Distinct().Order().ToArray(),
                    diagnostics,
                    blocks = BlockDescriptor.Available,
                    models = Catalog.Models,
                    tools = WorkflowDesign.Tools(),
                };
            var id = Id(p);
            var active = Catalog.Active.GetValueOrDefault(id);
            var draft = store.Draft(id);
            var expected = Fields.Number(p, "revision", 0);
            var basis =
                p.TryGetProperty("published", out var pv) && pv.ValueKind == JsonValueKind.Null
                    ? null
                    : Fields.Text(p, "published", 100);
            var legacyBody =
                active != null && DesignFor(active) == null ? bodies[active]
                : active == null && Catalog.ShowExamples && Catalog.Supports(id)
                    ? File.ReadAllText(
                        Path.Combine(AppContext.BaseDirectory, "Definitions", id + ".json")
                    )
                : null;
            if (action == "get")
                return new
                {
                    id,
                    published = active,
                    draft,
                    design = Projection(active),
                    models = Catalog.Models.Where(m => WorkflowDesign.ModelAllowed(m, id)).Select(m => m.Id).ToArray(),
                    history = store.HistoryVersions(id),
                    legacyDefinition = legacyBody,
                    conversion = legacyBody == null ? null : ConvertAgent(id, legacyBody),
                    legacy = active != null && DesignFor(active) == null
                        || active == null && Catalog.ShowExamples && Catalog.Supports(id),
                };
            if (action == "revision")
            {
                var v = Fields.Text(p, "version", 100) ?? "";
                if (!store.HistoryVersions(id).Contains(v))
                    throw new ApiError(404, "unknown_revision");
                var native = store.PublishedBody(id, v);
                var graph = native.GetProperty("root").GetProperty("type").GetString() == "Elsa.Flowchart" ? WorkflowDesign.Read(native) : null;
                return new { design = graph, native };
            }
            if ((draft?.Revision ?? 0) != expected || basis != active)
                throw new ApiError(409, "workflow_changed");
            if (action == "save")
            {
                var data = p.GetProperty("design");
                var graph =
                    data.Deserialize<WorkflowDesign>(WorkflowDesign.Json)
                    ?? throw new ApiError(422, "invalid_draft");
                if (
                    graph.Id != id
                    || graph.Title == null
                    || graph.Start == null
                    || graph.Rows == null
                    || graph.Rows.Length > 64
                    || graph.Rows.Any(r =>
                        r == null
                        || !WorkflowDesign.Identifier(r.Id)
                        || !WorkflowDesign.Kinds.Contains(r.Kind)
                        || r.Title == null
                        || r.Text == null
                        || r.Routes == null
                        || r.Routes.Any(e =>
                            e == null || !WorkflowDesign.Identifier(e.Id) || e.Label == null
                        )
                    )
                    || graph.Rows.Select(r => r.Id).Distinct().Count() != graph.Rows.Length
                    || Encoding.UTF8.GetByteCount(data.GetRawText()) > 32000
                )
                    throw new ApiError(422, "invalid_draft");
                ProtectedValues.Reject(data.GetRawText());
                return store.SaveDraft(id, expected, draft == null ? active : draft.Basis, JsonSerializer.SerializeToElement(graph, WorkflowDesign.Json));
            }
            if (action == "discard")
            {
                store.DiscardDraft(id, expected);
                return new { discarded = true };
            }
            if (action == "rebase" && draft != null)
                return store.SaveDraft(id, expected, active, draft.Design);
            if (action == "unpublish")
            {
                var file =
                    store.Files().SingleOrDefault(f => f.Id == id)
                    ?? throw new ApiError(404, "unknown_workflow");
                var design =
                    draft?.Design
                    ?? JsonSerializer.SerializeToElement(
                        Projection(active) ?? throw new ApiError(422, "legacy_read_only"),
                        WorkflowDesign.Json
                    );
                if (invalidIds.Contains(id) || diagnostics.ContainsKey(file.Path))
                    throw new ApiError(409, "file_changed");
                store.SaveDraft(id, expected, null, design);
                File.Delete(file.Path);
                await Refresh();
                return new { unpublished = true };
            }
            if (draft == null)
                throw new ApiError(404, "unknown_draft");
            var model = draft.Design.Deserialize<WorkflowDesign>(WorkflowDesign.Json)!;
            var errors = model.Check();
            if (action == "check")
                return new { errors };
            if (action is not ("publish" or "try"))
                throw new ApiError(404, "unknown_action");
            if (errors.Length != 0)
                throw new ApiError(422, string.Join("\n", errors));
            var body = model.Native();
            if (Encoding.UTF8.GetByteCount(body) > 32768)
                throw new ApiError(422, "definition_too_large");
            var version = Hash(body);
            var path =
                store.Files().SingleOrDefault(f => f.Id == id)?.Path
                ?? Path.Combine(location.Directory, id + ".json");
            var stored = new DefinitionFile(id, version, body, path);
            Prepare(body, version);
            await Import(body, version);
            if (action == "try")
            {
                store.RecordDefinition(stored, false);
                return store.CreateSession(
                    "local-operator",
                    id,
                    Fields.Text(p, "modelProfile", 64),
                    version
                );
            }
            if (draft.Basis != active || invalidIds.Contains(id) || diagnostics.ContainsKey(path))
                throw new ApiError(409, "publication_conflict");
            var temp = Path.Combine(
                location.Directory,
                "." + Guid.NewGuid().ToString("N") + ".tmp"
            );
            try
            {
                await File.WriteAllTextAsync(temp, body);
                var diskVersion = File.Exists(path) ? Hash(Encoding.UTF8.GetString(Skills.ReadFile(path, 32768))) : null;
                if (diskVersion != active) throw new ApiError(409, "file_changed");
                File.Move(temp, path, overwrite: active != null);
            }
            finally
            {
                File.Delete(temp);
            }
            store.RecordDefinition(stored, true);
            Catalog.Active[id] = version;
            scanned[path] = version;
            return store.SaveDraft(id, expected, version, draft.Design);
        }
        catch (Exception e) when (DefinitionError(e) && e is not ApiError)
        {
            throw new ApiError(422, e.Message);
        }
        finally
        {
            changes.Release();
        }
    }
}

public sealed record WorkflowDirectory(string Directory);
