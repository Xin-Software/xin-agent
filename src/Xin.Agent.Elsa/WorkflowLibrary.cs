using Xin.Agent.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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
        if (catalog.ShowExamples)
            foreach (var (name, version) in catalog.Builtins)
            {
                var file = Path.Combine(AppContext.BaseDirectory, "Definitions", name + ".json");
                var text = File.ReadAllText(file);
                using var document = JsonDocument.Parse(text);
                if (!document.RootElement.TryGetProperty("rows", out _)) throw new InvalidDataException("Built-in workflows require an editable typed definition.");
                var design = document.RootElement.Deserialize<WorkflowDesign>(WorkflowDesign.Json)!.PinTypes(catalog);
                var errors = design.Check(catalog);
                if (design.Id != name || errors.Length > 0) throw new InvalidDataException($"Invalid built-in {name}: {string.Join("; ", errors)}");
                var body = design.Native(catalog);
                using var native = JsonDocument.Parse(body);
                catalog.BuiltinDefinitions.Add(version, new(name, body, design, Contract(native.RootElement, version)));
                if (store.RevisionBody(version) is { } previous && previous != body)
                    throw new InvalidDataException($"Built-in revision {version} changed. Reset development state or restore its original definition.");
                store.RecordDefinition(new(name, version, body, file), false);
                await Import(body, version);
            }
        Directory.CreateDirectory(location.Directory);
        Skills.CheckPath(location.Directory);
        catalog.LoadRevision = LoadRevision;
        catalog.ReadContract = LoadContract;
        catalog.CallableRevisions = store.CallableRevisions;
        catalog.IsPublished = store.IsPublished;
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

    private readonly Dictionary<string, (Catalog.LoadedWorkflow Value, bool Imported)> cached = new(StringComparer.Ordinal);
    private readonly Queue<string> order = new();

    private CallableWorkflow? LoadContract(string version)
    {
        lock (cached)
            if (cached.TryGetValue(version, out var hit)) return hit.Value.Contract;
        if (store.RevisionBody(version) is not { } body || Hash(body) != version) return null;
        try
        {
            using var document = JsonDocument.Parse(body);
            return Contract(document.RootElement, version);
        }
        catch (Exception e) when (DefinitionError(e)) { return null; }
    }

    private CallableWorkflow? Contract(JsonElement definition, string version)
    {
        if (WorkflowDesign.ReadContract(definition) is not { } contract) return null;
        var id = Fields.Text(definition, "definitionId", 64)!;
        var item = new CallableWorkflow(id, id, version, contract.Description, contract.Input, contract.Grants, contract.Outcomes);
        catalog.ValidateCallable(item);
        return item;
    }

    private Catalog.LoadedWorkflow? LoadRevision(string version)
    {
        lock (cached)
            if (cached.TryGetValue(version, out var hit)) return hit.Value;
        // Never acquire the ledger writer while holding the cache lock. Admission may already own the writer.
        var body = store.RevisionBody(version);
        if (body == null) return null;
        try { return Remember(version, Parse(body, version)); }
        catch (Exception e) when (DefinitionError(e)) { return null; }
    }

    private Catalog.LoadedWorkflow Remember(string version, Catalog.LoadedWorkflow value, bool imported = false)
    {
        lock (cached)
        {
            if (cached.TryAdd(version, (value, imported)))
            {
                order.Enqueue(version);
                if (order.Count > location.CacheEntries) cached.Remove(order.Dequeue());
            }
            else if (imported) cached[version] = (value, true);
            return cached[version].Value;
        }
    }

    private Catalog.LoadedWorkflow Parse(string body, string version)
    {
        if (version != Hash(body)) throw new InvalidDataException("Workflow version fingerprint mismatch.");
        using var doc = JsonDocument.Parse(body);
        var def = doc.RootElement;
        var id = Fields.Text(def, "definitionId", 64);
        if (!WorkflowDesign.Identifier(id)) throw new InvalidDataException("Invalid workflow ID.");
        var root = def.GetProperty("root");
        if (root.GetProperty("type").GetString() != "Elsa.Flowchart")
            throw new InvalidDataException("Only typed workflow definitions are supported. Recreate obsolete development definitions.");
        var graph = WorkflowDesign.Read(def, catalog);
        var errors = graph.Check(catalog);
        if (errors.Length > 0) throw new InvalidDataException(string.Join("\n", errors));
        return new(id!, body, graph, Contract(def, version));
    }

    private async Task<Catalog.LoadedWorkflow> Prepare(string body, string version)
    {
        var loaded = Parse(body, version);
        await Import(body, version);
        return loaded;
    }

    internal async Task EnsureImported(string version, CancellationToken cancellationToken)
    {
        if (!version.StartsWith("local-", StringComparison.Ordinal)) return;
        lock (cached)
            if (cached.TryGetValue(version, out var hit) && hit.Imported) return;
        await changes.WaitAsync(cancellationToken);
        try
        {
            lock (cached)
                if (cached.TryGetValue(version, out var hit) && hit.Imported) return;
            var loaded = catalog.Revision(version) ?? throw new InvalidDataException("Pinned workflow unavailable.");
            await Import(loaded.Body, version);
            Remember(version, loaded, imported: true);
        }
        finally { changes.Release(); }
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
            return model != null && model.Check(catalog).Length == 0 && Hash(model.Native(catalog)) == file.Version;
        }
        catch (Exception e) when (DefinitionError(e)) { return false; }
    }

    private async Task Refresh()
    {
        Directory.CreateDirectory(location.Directory);
        Skills.CheckPath(location.Directory);
        var entries = new Dictionary<string, List<DefinitionFile>>();
        var paths = Directory.EnumerateFiles(location.Directory, "*.json").Take(257).Order().ToArray();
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
        var candidates = new Dictionary<string, CallableWorkflow>();
        foreach (var list in entries.Values.Where(l => l.Count == 1 && scanned.GetValueOrDefault(l[0].Path) != l[0].Version))
            try
            {
                using var document = JsonDocument.Parse(list[0].Body);
                if (Contract(document.RootElement, list[0].Version) is { } contract)
                    candidates[list[0].Version] = contract;
            }
            catch (Exception e) when (DefinitionError(e)) { errors[list[0].Path] = e.Message; }
        catalog.PendingContracts = candidates;
        try
        {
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
                    if (errors.ContainsKey(file.Path)) continue;
                    var loaded = await Prepare(file.Body, file.Version);
                    if (!files.Contains(new WorkflowFileReference(file.Id, file.Version, file.Path)))
                    {
                        var previous = files.SingleOrDefault(f => f.Id == id);
                        var draft = store.Draft(id);
                        if (draft != null && draft.Basis == previous?.Version && MatchesDraft(file, draft))
                            store.PublishDraft(file, draft);
                        else
                            store.RecordDefinition(file, true);
                    }
                    Remember(file.Version, loaded, imported: true);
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
        }
        finally { catalog.PendingContracts = new Dictionary<string, CallableWorkflow>(); }
        foreach (var obsolete in scanned.Keys.Except(paths).ToArray()) scanned.Remove(obsolete);
        invalidIds = entries.Where(pair => pair.Value.Any(f => errors.ContainsKey(f.Path))).Select(pair => pair.Key).ToHashSet();
        diagnostics = errors;
    }

    private object? Projection(string? version) => catalog.DesignFor(version) is { } g ? g : null;

    private async Task<RunSession> TestSession(WorkflowDesign model, string owner, string? workspace)
    {
        var body = model.Native(catalog);
        if (Encoding.UTF8.GetByteCount(body) > 32768) throw new ApiError(422, "definition_too_large");
        var version = Hash(body);
        var prepared = await Prepare(body, version);
        store.RecordDefinition(new(model.Id, version, body, Path.Combine(location.Directory, model.Id + ".json")), false);
        Remember(version, prepared, imported: true);
        return sessions.CreateSession(owner, model.Id, version, workspace);
    }

    public async Task<object> Manage(string action, JsonElement p, string owner)
    {
        await changes.WaitAsync();
        try
        {
            await Refresh();
            if (action is "bindings" or "contracts")
            {
                Fields.Object(p, "design", "activity", "schema", "after", "outcome", "recovery");
                var graph = p.GetProperty("design").Deserialize<WorkflowDesign>(WorkflowDesign.Json);
                if (graph?.Data == null || graph.Rows is not { Length: > 0 and <= 64 } || graph.Rows.Any(r => r == null || r.Routes == null) ||
                    graph.Rows.Select(r => r.Id).Distinct().Count() != graph.Rows.Length)
                    throw new ApiError(422, "invalid_typed_design");
                try
                {
                    graph = graph.PinTypes(catalog);
                    var activity = Fields.Text(p, "activity", 64);
                    var selected = graph.Rows.SingleOrDefault(r => r.Id == activity) ?? throw new ApiError(422, "unknown_activity");
                    var typedWorkflow = new TypedWorkflow(graph, catalog);
                    var allowed = catalog.DiscoverTools(owner).Select(t => t.Id).ToHashSet();
                    foreach (var r in graph.Rows)
                        if (catalog.PinTool(r) is { } tool && !allowed.Contains(tool.Binding))
                            throw new ApiError(403, "tool_unavailable");
                    if (action == "contracts")
                    {
                        var descriptor = catalog.Activities[selected.Kind];
                        var left = selected.Kind == "Condition" && selected.Value?.Source is { Length: > 0 } key ? typedWorkflow.SourceSchema(key) : null;
                        return new
                        {
                            input = left != null && left.Type is not ("object" or "array") ? TypedWorkflow.Comparison(left).Document : typedWorkflow.Input(selected)?.Document,
                            operators = left == null ? null : TypedWorkflow.Operators(left),
                            output = typedWorkflow.IndependentOutputs(selected) ? (JsonElement?)null : typedWorkflow.Output(selected).Document,
                            outputPorts = typedWorkflow.OutputContracts(selected),
                            configuration = descriptor.Configuration,
                            failure = TypedWorkflow.Failure.Document,
                            inferenceSettings = selected.IsAi ? TypedWorkflow.Settings.ToDictionary(k => k.Key, k => k.Value.Document) : null,
                            recoveryInput = selected.Kind is not ("Workflow Input" or "Return" or "Parallel" or "Join" or "Merge" or "Race" or "Loop" or "Cancel" or "Wait for settlement") && selected.Right == null
                                ? typedWorkflow.Input(selected)?.Document : (JsonElement?)null,
                            operationalContinuationRequired = selected.Kind != "Parallel" && typedWorkflow.DeclaredOutcomes(selected).Length > 1,
                            outcomes = typedWorkflow.DeclaredOutcomes(selected).Select(o => o.Id).Append("operational").Distinct(),
                            declaredOutcomes = typedWorkflow.DeclaredOutcomes(selected)
                        };
                    }
                    var destination = ValueSchema.Compile(p.GetProperty("schema"), NamedTypes.Definitions(catalog.Types, graph.LocalTypes));
                    var bindings = new List<object>();
                    void Add(string name, ValueSchema source)
                    {
                        if (bindings.Count >= 512) return;
                        bindings.Add(new { source = name, schema = source.Document, compatible = source.AssignableTo(destination) });
                        if ((source.Type == "context" ? ContextContract.Structure : source.Document).TryGetProperty("properties", out var properties))
                            foreach (var property in properties.EnumerateObject())
                                if (source.Property(property.Name) is { } child) Add(name + "." + property.Name, child);
                    }
                    if (p.TryGetProperty("recovery", out var recovery) && recovery.ValueKind == JsonValueKind.True) Add("error", TypedWorkflow.Failure);
                    var keys = graph.Rows.Select(r => r.Id).ToHashSet();
                    if (graph.Callable != null) Add("input", ValueSchema.Compile(JsonSerializer.SerializeToElement(graph.Callable.Input.Schema())));
                    HashSet<string> available = [];
                    if (keys.Contains(graph.Start) && graph.Rows.All(r => r.Routes.All(e => e != null && (e.To == "$finish" || keys.Contains(e.To!)))))
                        WorkflowConnections.Validate(graph, catalog, (r, before) =>
                        {
                            if (r.Id == activity) available.UnionWith(before);
                        }).ToArray();
                    if (p.TryGetProperty("after", out var after) && after.ValueKind == JsonValueKind.True && activity != null)
                    {
                        var outcome = Fields.Text(p, "outcome", 64);
                        if (outcome != null && !selected.Routes.Any(route => route.Id == outcome)) throw new ApiError(422, "unknown_outcome");
                        available = TypedWorkflow.OnOutcome(selected, outcome ?? "done", available);
                    }
                    foreach (var v in graph.Data!.Variables)
                        if (available.Contains(v.Key) || v.InitialValue.ValueKind != JsonValueKind.Undefined) Add(v.Key, ValueSchema.Compile(v.Schema));
                    foreach (var r in graph.Rows)
                        foreach (var route in r.Routes)
                            if (available.Contains(TypedWorkflow.PortKey(r, route.Id))) Add(TypedWorkflow.PortKey(r, route.Id), typedWorkflow.Output(r, route.Id));
                    foreach (var r in graph.Rows.Where(r => !typedWorkflow.IndependentOutputs(r) && available.Contains(r.Id))) Add(r.Id, typedWorkflow.Output(r));
                    foreach (var r in graph.Rows.Where(r => available.Contains("failure." + r.Id))) Add("failure." + r.Id, TypedWorkflow.Failure);
                    return bindings;
                }
                catch (InvalidDataException e) { throw new ApiError(422, e.Message); }
            }
            if (action == "list")
                return new
                {
                    workflows = catalog.Names.Concat(store.DraftIds()).Distinct().Order().ToArray(),
                    diagnostics,
                    blocks = BlockDescriptor.Available(catalog),
                    providers = catalog.Discover(owner).Where(r => r.Type == "provider" && r.Capabilities != null),
                    models = catalog.Models,
                    assistantPreviews = true,
                    dataVersion = 2,
                    contextStructure = ContextContract.Structure,
                    types = catalog.Types,
                    toolDescriptors = catalog.DiscoverTools(owner),
                    tools = catalog.ActiveToolGrants.Where(t => catalog.TryCallable(t, out var target)
                        ? catalog.Permits(owner, "workflow/" + target.Name) && catalog.Available(target) && (catalog.Active.GetValueOrDefault(target.Workflow) ?? target.Version) == target.Version
                        : catalog.Permits(owner, t.StartsWith("command:", StringComparison.Ordinal) ? "command/" + t[8..] : "tool/" + t)),
                    callables = catalog.Discover(owner).Select(r => r.Capabilities).OfType<CallableWorkflow>().ToDictionary(c => c.Binding, c => new { c.Name, c.Description, c.Version, c.Input, c.Outcomes, inputSchema = c.Input.Schema(), c.Grants }),
                    resources = catalog.Discover(owner).Select(r => r.Type + "/" + r.Id),
                };
            if (action == "tool-test-session")
            {
                Fields.Object(p, "tool", "workspaceId");
                var key = Fields.Text(p, "tool", 256);
                var tool = catalog.DiscoverTools(owner).SingleOrDefault(t => t.Id == key) ?? throw new ApiError(403, "tool_unavailable");
                var block = catalog.Activities.Values.SingleOrDefault(d => d.Configuration?.Any(f => f.ResourceType == "tool") == true)
                    ?? throw new ApiError(422, "tool_activity_unavailable");
                var field = block.Configuration!.Single(f => f.ResourceType == "tool");
                var contract = tool.Capabilities as ToolDescriptor ?? throw new ApiError(422, "tool_contract_unavailable");
                var graph = new WorkflowDesign("tool-test", "Test " + tool.Id, "request",
                [
                    new("request", "Tool arguments", "Workflow Input", "", [new("done", "Done", "invoke")]),
                    new("invoke", tool.Id, block.Kind, "", [new("Done", "Done", "ret")],
                        Configuration: new() { [field.Name] = JsonSerializer.SerializeToElement(key) }, Value: new("reference", Source: "ports.request.done")),
                    new("ret", "Return", "Return", "", [new("done", "Done", "$finish")],
                        Value: new("reference", Source: "ports.invoke.Done"), Outcome: "done")
                ], Callable: new("Test " + tool.Id, new("schema", Contract: contract.InputSchema), [],
                    [new("done", "Done", contract.OutputSchema)]), Data: new(2, []), Scheduling: "explicit");
                var issues = graph.Check(catalog);
                if (issues.Length != 0) throw new ApiError(422, string.Join("\n", issues));
                return await TestSession(graph, owner, Fields.Text(p, "workspaceId", 64));
            }
            var id = Id(p);
            var active = catalog.Active.GetValueOrDefault(id);
            var draft = store.Draft(id);
            var expected = Fields.Number(p, "revision", 0);
            var basis =
                p.TryGetProperty("published", out var pv) && pv.ValueKind == JsonValueKind.Null
                    ? null
                    : Fields.Text(p, "published", 100);
            if (action == "get")
                return new
                {
                    id,
                    published = active,
                    draft,
                    design = Projection(active ?? (catalog.ShowExamples ? catalog.Builtins.GetValueOrDefault(id) : null)),
                    models = catalog.Models.Where(m => WorkflowDesign.ModelAllowed(m, id)).Select(m => m.Id).ToArray(),
                    history = store.HistoryVersions(id),
                };
            if (action == "revision")
            {
                var v = Fields.Text(p, "version", 100) ?? "";
                if (!store.IsPublished(id, v))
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
                var previous = draft?.Design.Deserialize<WorkflowDesign>(WorkflowDesign.Json) ?? catalog.DesignFor(active);
                if ((previous?.Data != null || previous?.LocalTypes != null ||
                    previous?.Callable?.Input?.Contract != null) && Fields.Number(p, "dataVersion", 0) != 2)
                    throw new ApiError(409, "typed_workflow_editor_required");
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
                        Projection(active) ?? throw new ApiError(422, "workflow_projection_unavailable"),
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
            if (action == "try") return await TestSession(model, owner, Fields.Text(p, "workspaceId", 64));
            var body = model.Native(catalog);
            if (Encoding.UTF8.GetByteCount(body) > 32768)
                throw new ApiError(422, "definition_too_large");
            var version = Hash(body);
            var path =
                store.Files().SingleOrDefault(f => f.Id == id)?.Path
                ?? Path.Combine(location.Directory, id + ".json");
            var stored = new DefinitionFile(id, version, body, path);
            var prepared = await Prepare(body, version);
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
            Remember(version, prepared, imported: true);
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

public sealed record WorkflowDirectory(string Directory, int CacheEntries = 16);
