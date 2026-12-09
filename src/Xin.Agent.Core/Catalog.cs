using System.Collections.Concurrent;
using System.Text.Json;

namespace Xin.Agent.Service;

public sealed class Catalog
{
    internal sealed record LoadedWorkflow(string Id, string Body, WorkflowDesign? Design, bool UsesSessionModel);
    internal ConcurrentDictionary<string, LoadedWorkflow> Versions { get; } = new();
    internal bool Known(string version) => Versions.ContainsKey(version);
    internal WorkflowDesign? DesignFor(string? version) =>
        version == null ? null : Versions.GetValueOrDefault(version)?.Design;

    private readonly Dictionary<string, Func<JsonElement, bool>> sessionModelRules = new();
    private readonly Dictionary<string, Func<string, JsonElement, WorkflowDesign>> conversions = new();
    internal bool UsesSessionModel(JsonElement root) =>
        sessionModelRules.TryGetValue(root.GetProperty("type").GetString()!, out var rule) && rule(root);

    internal WorkflowDesign? ConvertDefinition(string id, string body)
    {
        using var document = JsonDocument.Parse(body);
        var type = document.RootElement.GetProperty("root").GetProperty("type").GetString()!;
        return conversions.TryGetValue(type, out var convert) ? convert(id, document.RootElement) : null;
    }

    internal object? Entry(string? version) =>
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

    internal Dictionary<string, BlockDescriptor> Activities { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, BlockDescriptor> ActivityTypes { get; } = new(StringComparer.Ordinal);
    internal void RegisterActivity(BlockDescriptor descriptor)
    {
        if (!Activities.TryAdd(descriptor.Kind, descriptor) || !ActivityTypes.TryAdd(descriptor.NativeType!, descriptor))
            throw new InvalidDataException($"Duplicate authorable activity {descriptor.Kind}");
    }

    internal bool Grants(BlockDescriptor descriptor) => descriptor.GrantType == null ||
        Resources.Any(r => r.Type == descriptor.GrantType && r.Id == descriptor.GrantId);

    private readonly Dictionary<string, HashSet<string>?> principalGrants = new(StringComparer.Ordinal);
    internal void RegisterPrincipal(ExecutionPrincipal principal) =>
        principalGrants.Add(principal.Subject, principal.ResourceGrants?.ToHashSet(StringComparer.Ordinal));
    internal IReadOnlySet<string>? SubjectGrants(string owner) => principalGrants.GetValueOrDefault(owner);
    internal bool Permits(string owner, string key) => (principalGrants.Count == 0 || principalGrants.ContainsKey(owner)) &&
        (SubjectGrants(owner)?.Contains(key) ?? true);

    internal readonly AsyncLocal<(string Run, string Block, string Visit)?> CurrentBlock = new();

    public ProtectedValues Secrets { get; } = new();
    internal Dictionary<string, Action<JsonElement>> LegacyValidators { get; } = new(StringComparer.Ordinal);
    public void RegisterLegacyActivity(string type, Action<JsonElement> validate,
        Func<JsonElement, bool>? usesSessionModel = null, Func<string, JsonElement, WorkflowDesign>? convert = null)
    {
        EnsureConfigurable();
        LegacyValidators.Add(type, validate);
        if (usesSessionModel != null) sessionModelRules.Add(type, usesSessionModel);
        if (convert != null) conversions.Add(type, convert);
    }

    internal LocalDefinitions Legacy { get; }
    public Catalog() => Legacy = new(this);

    private readonly List<ModelChoice> models = [];
    public IReadOnlyList<ModelChoice> Models => models.AsReadOnly();
    public void RegisterModel(ModelChoice choice)
    {
        EnsureConfigurable();
        if (models.Any(m => m.Id == choice.Id)) throw new InvalidDataException($"Duplicate model {choice.Id}");
        models.Add(choice);
    }
    public void EnableSessionModel(string workflow)
    {
        EnsureConfigurable();
        selectableModelWorkflows.Add(workflow);
    }
    private void EnsureConfigurable()
    {
        if (sealedPolicy) throw new InvalidOperationException("Host capabilities already sealed");
    }

    private HashSet<string> selectableModelWorkflows { get; } = [];
    public IEnumerable<ModelChoice> Choices(string workflow, string? version = null) => DesignFor(version ?? Active.GetValueOrDefault(workflow)) is { } graph
        ? Models.Where(m => graph.Rows.Any(r => Activities.GetValueOrDefault(r.Kind)?.Fields.Contains("model") == true && r.Model == "session.model") && WorkflowDesign.ModelAllowed(m, workflow)) : selectableModelWorkflows.Contains(workflow) || Versions.GetValueOrDefault(version ?? Active.GetValueOrDefault(workflow) ?? "")?.UsesSessionModel == true
        ? Models.Where(p => p.Workflows.Contains(workflow)) : [];
    private readonly HashSet<string> toolGrants = new(StringComparer.Ordinal);
    public IEnumerable<string> ToolGrants => toolGrants.Concat(authoredCalls.Keys).Order(StringComparer.Ordinal);
    public void RegisterTool(string grant)
    {
        EnsureConfigurable();
        if (!toolGrants.Add(grant)) throw new InvalidDataException($"Duplicate tool grant {grant}");
    }
    private readonly Dictionary<(string Type, string Id), Resource> resources = [];
    private bool sealedPolicy;
    public void RegisterResources(IResourceProvider provider)
    {
        foreach (var resource in provider.Metadata) AddResource(resource);
    }

    public InvocationLimits CallLimits { get; internal set; } = new();
    public IReadOnlyDictionary<string, CallableWorkflow> Callables => callables;
    private readonly ConcurrentDictionary<string, CallableWorkflow> callables = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CallableWorkflow> authoredCalls = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, CallableWorkflow> LegacyCalls => legacyCalls;
    private readonly Dictionary<string, CallableWorkflow> legacyCalls = new();
    public void RegisterLegacyCall(string workflow, string version, string[] grants)
    {
        EnsureConfigurable();
        var target = new CallableWorkflow(workflow, workflow, version, "Legacy pinned workflow", new("string"), new("string"), grants) { CompatibilityOnly = true };
        legacyCalls.Add(version, target);
        callables.TryAdd(target.Binding, target);
    }

    public void RegisterCallable(CallableWorkflow item)
    {
        EnsureConfigurable();
        ValidateCallable(item);
        if (!callables.TryAdd(item.Binding, item)) throw new InvalidDataException("duplicate_callable");
        AddResource(new Resource("workflow", item.Name, 1, item.Revision, item.Description) { Capabilities = item });
        RegisterTool(item.Binding);
    }

    internal static void ValidateCallable(CallableWorkflow item)
    {
        if (!WorkflowDesign.Identifier(item.Name) || !WorkflowDesign.Identifier(item.Workflow) ||
            string.IsNullOrEmpty(item.Version) || item.Version.Length > 128 || !item.Version.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            string.IsNullOrWhiteSpace(item.Description) || item.Description.Length > 512 || item.Input == null || item.Output == null ||
            item.Grants == null || item.Grants.Length > 128 || item.Grants.Any(g => string.IsNullOrEmpty(g) || !g.Contains('/') || g.Length > 192))
            throw new InvalidDataException("invalid_callable");
        item.Input.CheckSchema();
        item.Output.CheckSchema();

    }

    internal void IndexCallable(string id, string version, CallableContract contract)
    {
        var item = new CallableWorkflow(id, id, version, contract.Description, contract.Input, contract.Output, contract.Grants);
        ValidateCallable(item);
        if (callables.GetOrAdd(item.Binding, item).Revision != item.Revision) throw new InvalidDataException("callable_conflict");
        authoredCalls[item.Binding] = item;
    }

    private readonly ConcurrentDictionary<string, byte> publishedVersions = new(StringComparer.Ordinal);
    internal void Published(string version) => publishedVersions.TryAdd(version, 0);

    internal bool Available(CallableWorkflow item) => (!authoredCalls.ContainsKey(item.Binding) ||
        publishedVersions.ContainsKey(item.Version) && DesignFor(Active.GetValueOrDefault(item.Workflow))?.Callable != null) && RegisteredVersion(item);
    private bool RegisteredVersion(CallableWorkflow item) =>
        ShowExamples && Builtins.GetValueOrDefault(item.Workflow) == item.Version ||
        Active.ContainsKey(item.Workflow) && publishedVersions.ContainsKey(item.Version) && Versions.TryGetValue(item.Version, out var loaded) && loaded.Id == item.Workflow;

    public string PolicyRevision { get; private set; } = "";
    internal void SealPolicy(string? endpoint, ExecutionLimits limits)
    {
        var inputs = Resources.OrderBy(r => r.Type).ThenBy(r => r.Id).Select(r => new { r.Type, r.Id, r.Revision });
        sealedPolicy = true;
        PolicyRevision = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { inputs, endpoint, limits })));
    }

    public IEnumerable<Resource> Resources => resources.Values;
    public void AddResource(Resource resource)
    {
        if (sealedPolicy || !resources.TryAdd((resource.Type, resource.Id), resource))
            throw new InvalidOperationException($"Resource registration failed: {resource.Type}/{resource.Id}");
    }

    public IEnumerable<Resource> Discover(string owner) => Resources.Where(r => r.Capabilities is not CallableWorkflow callable || Available(callable)).Concat(authoredCalls.Values
        .Where(c => Active.GetValueOrDefault(c.Workflow) == c.Version && Available(c))
        .Select(c => new Resource("workflow", c.Name, 1, c.Revision, c.Description) { Capabilities = c })).Where(r => Permits(owner, r.Type + "/" + r.Id))
        .OrderByDescending(r => r.Type == "skill");

    internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Active = new();
    internal IReadOnlyDictionary<string, string> Builtins => definitions;
    internal bool ShowExamples { get; set; } = true;
    public bool Supports(string name) => definitions.ContainsKey(name);
    public IReadOnlyCollection<string> Names => Active.Keys.Concat(ShowExamples ? definitions.Keys : []).Distinct().Order().ToArray();
    private readonly Dictionary<string, string> definitions = new() { ["echo"] = "xin-echo-v1", ["confirm"] = "xin-confirm-v1" };
    public string? Gate(string workflow) => workflow switch { "confirm" => "confirmation", "choice" or "text" or "structured" or "wait-event" or "delegate" => workflow, _ => null };
    public void Register(string name, string version)
    {
        EnsureConfigurable();
        definitions.Add(name, version);
    }
    public string Version(string name) => Active.TryGetValue(name, out var managed) ? managed : ShowExamples && definitions.TryGetValue(name, out var version) ? version : throw new ApiError(422, "unknown_workflow");
}
