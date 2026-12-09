using Xin.Agent.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Models;

namespace Xin.Agent.Workflows;

public sealed class WorkflowLibrary(
    IServiceScopeFactory scopes,
    IWorkflowDefinitions store,
    ISessionStore sessions,
    WorkflowDirectory location,
    Catalog catalog
) : BackgroundService
{
    private readonly SemaphoreSlim changes = new(1);
    private Dictionary<string, string> diagnostics = [];
    private HashSet<string> invalidIds = [];
    private readonly Dictionary<string, string> scanned = [];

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
        using var scope = scopes.CreateScope();
        await AuthoringExtensions.LoadDescriptors(scope.ServiceProvider, catalog);
        Directory.CreateDirectory(location.Directory);
        Skills.CheckPath(location.Directory);
        foreach (var id in store.DraftIds()) foreach (var version in store.HistoryVersions(id)) catalog.Published(version);
        var revisions = store.Revisions();
        foreach (var rev in revisions)
            try { IndexCallable(rev.Id, rev.Version, rev.Body); } catch (Exception e) when (DefinitionError(e)) { }
        foreach (var rev in revisions)
        {
            try
            {
                await Prepare(rev.Body, rev.Version);
            }
            catch (Exception e) when (DefinitionError(e))
            {
                continue;
            }
        }
        foreach (var file in store.Files())
            if (Path.GetDirectoryName(file.Path) != Path.TrimEndingDirectorySeparator(location.Directory)) store.RemoveFile(file.Id);
            else if (catalog.Known(file.Version)) catalog.Active[file.Id] = file.Version;
        await Refresh();
        sessions.PinOlderSessions();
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

    private void IndexCallable(string id, string version, string body)
    {
        using var doc = JsonDocument.Parse(body);
        if (Hash(body) == version && WorkflowDesign.ReadContract(doc.RootElement) is { } contract)
            catalog.IndexCallable(id, version, contract);
    }

    private async Task Prepare(string body, string version)
    {
        if (version != Hash(body)) throw new InvalidDataException("Workflow version fingerprint mismatch.");
        if (catalog.Known(version)) return;
        using var doc = JsonDocument.Parse(body);
        var def = doc.RootElement;
        var id = Fields.Text(def, "definitionId", 64);
        if (!WorkflowDesign.Identifier(id))
            throw new InvalidDataException("Invalid workflow ID.");
        WorkflowDesign? graph = null;
        if (def.GetProperty("root").GetProperty("type").GetString() == "Elsa.Flowchart")
        {
            graph = WorkflowDesign.Read(def, catalog);
            var errors = graph.Check(catalog);
            if (errors.Length > 0)
                throw new InvalidDataException(string.Join("\n", errors));
        }
        else
        {
            catalog.Legacy.ValidateLegacy(def, version);
        }
        if (graph?.Callable != null) catalog.IndexCallable(id!, version, graph.Callable);
        await Import(body, version);
        catalog.Versions[version] = new(id!, body, graph, graph == null && catalog.UsesSessionModel(def.GetProperty("root")));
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

    private bool MatchesDraft(DefinitionFile file, WorkflowDraft draft)
    {
        try
        {
            var model = draft.Design.Deserialize<WorkflowDesign>(WorkflowDesign.Json);
            return model != null && model.Check(catalog).Length == 0 && (Hash(model.Native(catalog)) == file.Version || Hash(model.Native(catalog, historicalLiteralTypes: true)) == file.Version);
        }
        catch (Exception e) when (DefinitionError(e)) { return false; }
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
        foreach (var list in entries.Values.Where(l => l.Count == 1 && scanned.GetValueOrDefault(l[0].Path) != l[0].Version))
            try { IndexCallable(list[0].Id, list[0].Version, list[0].Body); } catch (Exception e) when (DefinitionError(e)) { }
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
                && catalog.Active.GetValueOrDefault(id) == file.Version
            )
                continue;
            try
            {
                await Prepare(file.Body, file.Version);
                if (!files.Contains(file))
                {
                    var previous = files.SingleOrDefault(f => f.Id == id);
                    var draft = store.Draft(id);
                    if (draft != null && draft.Basis == previous?.Version && MatchesDraft(file, draft))
                        store.PublishDraft(file, draft);
                    else
                        store.RecordDefinition(file, true);
                }
                catalog.Published(file.Version);
                catalog.Active[id] = file.Version;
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
                catalog.Active.TryRemove(file.Id, out _);
                scanned.Remove(file.Path);
                store.RemoveFile(file.Id);
            }
        invalidIds = entries.Where(pair => pair.Value.Any(f => errors.ContainsKey(f.Path))).Select(pair => pair.Key).ToHashSet();
        diagnostics = errors;
    }

    private object? Projection(string? version) => catalog.DesignFor(version) is { } g ? g : null;

    public async Task<object> Manage(string action, JsonElement p, string owner)
    {
        await changes.WaitAsync();
        try
        {
            await Refresh();
            if (action == "list")
                return new
                {
                    workflows = catalog.Names.Concat(store.DraftIds()).Distinct().Order().ToArray(),
                    diagnostics,
                    blocks = BlockDescriptor.Available(catalog),
                    models = catalog.Models,
                    tools = catalog.ToolGrants.Where(t => !catalog.Callables.TryGetValue(t, out var target) || catalog.Permits(owner, "workflow/" + target.Name) && catalog.Available(target) && (catalog.Active.GetValueOrDefault(target.Workflow) ?? target.Version) == target.Version),
                    callableOutputs = catalog.Discover(owner).Select(r => r.Capabilities).OfType<CallableWorkflow>().ToDictionary(c => c.Binding, c => c.Output.Schema()),
                    resources = catalog.Discover(owner).Select(r => r.Type + "/" + r.Id),
                };
            var id = Id(p);
            var active = catalog.Active.GetValueOrDefault(id);
            var draft = store.Draft(id);
            var expected = Fields.Number(p, "revision", 0);
            var basis =
                p.TryGetProperty("published", out var pv) && pv.ValueKind == JsonValueKind.Null
                    ? null
                    : Fields.Text(p, "published", 100);
            var legacyBody =
                active != null && catalog.DesignFor(active) == null ? catalog.Versions[active].Body
                : active == null && catalog.ShowExamples && catalog.Supports(id)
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
                    models = catalog.Models.Where(m => WorkflowDesign.ModelAllowed(m, id)).Select(m => m.Id).ToArray(),
                    history = store.HistoryVersions(id),
                    legacyDefinition = legacyBody,
                    conversion = legacyBody == null ? null : catalog.ConvertDefinition(id, legacyBody),
                    legacy = active != null && catalog.DesignFor(active) == null
                        || active == null && catalog.ShowExamples && catalog.Supports(id),
                };
            if (action == "revision")
            {
                var v = Fields.Text(p, "version", 100) ?? "";
                if (!store.HistoryVersions(id).Contains(v))
                    throw new ApiError(404, "unknown_revision");
                var native = store.PublishedBody(id, v);
                var graph = catalog.DesignFor(v);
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
                        || !catalog.Activities.ContainsKey(r.Kind)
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
                catalog.Secrets.Reject(data.GetRawText());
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
            var errors = model.Check(catalog);
            if (action == "check")
                return new { errors };
            if (action is not ("publish" or "try"))
                throw new ApiError(404, "unknown_action");
            if (errors.Length != 0)
                throw new ApiError(422, string.Join("\n", errors));
            var body = model.Native(catalog);
            if (Encoding.UTF8.GetByteCount(body) > 32768)
                throw new ApiError(422, "definition_too_large");
            var version = Hash(body);
            var path =
                store.Files().SingleOrDefault(f => f.Id == id)?.Path
                ?? Path.Combine(location.Directory, id + ".json");
            var stored = new DefinitionFile(id, version, body, path);
            await Prepare(body, version);
            if (action == "try")
            {
                store.RecordDefinition(stored, false);
                return sessions.CreateSession(
                    owner,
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
            var published = store.PublishDraft(stored, draft);
            catalog.Published(version);
            catalog.Active[id] = version;
            scanned[path] = version;
            return published;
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
