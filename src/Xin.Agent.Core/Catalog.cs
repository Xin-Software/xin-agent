using System.Collections.Concurrent;
using System.Text.Json;

namespace Xin.Agent.Core;

public sealed class Catalog
{
    internal sealed record LoadedWorkflow(string Id, string Body, WorkflowDesign? Design, CallableWorkflow? Contract);
    internal Func<string, LoadedWorkflow?> LoadRevision { get; set; } = _ => null;
    internal Func<List<string>> CallableRevisions { get; set; } = () => [];
    internal Func<string, CallableWorkflow?> ReadContract { get; set; } = _ => null;
    internal Func<string, string, bool> IsPublished { get; set; } = (_, _) => false;
    internal Dictionary<string, LoadedWorkflow> BuiltinDefinitions { get; } = new(StringComparer.Ordinal);
    internal LoadedWorkflow? Revision(string? version) => version == null ? null :
        BuiltinDefinitions.GetValueOrDefault(version) ?? (version.StartsWith("local-", StringComparison.Ordinal) ? LoadRevision(version) : null);
    internal bool Known(string version) => Revision(version) != null;
    internal WorkflowDesign? DesignFor(string? version) => Revision(version)?.Design;

    public bool UsesTypedData(string version) => DesignFor(version)?.Data != null;

    internal object? Entry(string? version) =>
        DesignFor(version) is { } graph
            ? new
            {
                graph.Entry.Kind,
                graph.Entry.Title,
                graph.Entry.Text,
                inputSchema = graph.Data == null ? null : graph.Callable?.Input.Contract ?? (graph.Entry.Kind == "Text input" ? graph.Entry.ResponseSchema : null),
                options = graph
                    .Entry.Routes.Where(r => r.Id is not ("failed" or "operational"))
                    .Select(r => new { r.Id, r.Label, value = graph.Data != null && graph.Entry.Kind == "Choice" ? r.Id : r.Label }),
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
        (SubjectGrants(owner)?.Contains(key) ?? !explicitGrants.Contains(key));
    private readonly HashSet<string> explicitGrants = [];

    internal readonly AsyncLocal<(string Run, string Block, string Visit)?> CurrentBlock = new();

    public IReadOnlyList<TypeRevision> Types { get; internal set; } = [];
    public ProtectedValues Secrets { get; } = new();
    public ExecutionPreviews Previews { get; }
    public Catalog()
    {
        Previews = new(Secrets);
    }

    private readonly List<ModelChoice> models = [];
    public IReadOnlyList<ModelChoice> Models => models.AsReadOnly();
    public void RegisterModel(ModelChoice choice)
    {
        EnsureConfigurable();
        if (models.Any(m => m.Id == choice.Id)) throw new InvalidDataException($"Duplicate model {choice.Id}");
        models.Add(choice);
    }
    private void EnsureConfigurable()
    {
        if (sealedPolicy) throw new InvalidOperationException("Host capabilities already sealed");
    }

    private readonly HashSet<string> toolGrants = new(StringComparer.Ordinal);
    public IEnumerable<string> ToolGrants => toolGrants.Concat(HistoricalContracts().Select(c => c.Binding)).Order(StringComparer.Ordinal);
    internal IEnumerable<string> ActiveToolGrants => toolGrants.Concat(ActiveContracts().Select(c => c.Binding)).Order(StringComparer.Ordinal);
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
    public IReadOnlyDictionary<string, CallableWorkflow> Callables =>
        callables.Values.Concat(HistoricalContracts()).DistinctBy(c => c.Binding).ToDictionary(c => c.Binding);
    // A directory refresh can validate mutually referencing files before either is published.
    internal volatile IReadOnlyDictionary<string, CallableWorkflow> PendingContracts = new Dictionary<string, CallableWorkflow>();
    internal CallableWorkflow? ContractForVersion(string version) =>
        PendingContracts.GetValueOrDefault(version) ?? BuiltinDefinitions.GetValueOrDefault(version)?.Contract ?? (version.StartsWith("local-", StringComparison.Ordinal) ? ReadContract(version) : null);
    public bool TryCallable(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CallableWorkflow? target)
    {
        if (callables.TryGetValue(key, out target)) return true;
        var split = key.LastIndexOf('@');
        if (split > 0 && key.StartsWith("workflow:", StringComparison.Ordinal) &&
            ContractForVersion(key[(split + 1)..]) is { } candidate && candidate.Binding == key)
        {
            target = candidate;
            return true;
        }
        return false;
    }
    internal bool HasTool(string key) => toolGrants.Contains(key) || TryCallable(key, out _);
    internal IEnumerable<CallableWorkflow> MatchingContracts(string version) =>
        callables.Values.Where(c => c.Version == version).Concat(ContractForVersion(version) is { } c ? [c] : []).DistinctBy(c => c.Binding);
    private IEnumerable<CallableWorkflow> HistoricalContracts() =>
        CallableRevisions().Select(ContractForVersion).OfType<CallableWorkflow>();
    private IEnumerable<CallableWorkflow> ActiveContracts() =>
        Active.Values.Select(ContractForVersion).OfType<CallableWorkflow>()
            .Concat(ShowExamples ? BuiltinDefinitions.Values.Select(v => v.Contract).OfType<CallableWorkflow>() : []).DistinctBy(c => c.Binding);
    private readonly ConcurrentDictionary<string, CallableWorkflow> callables = new(StringComparer.Ordinal);
    public void RegisterCallable(CallableWorkflow item)
    {
        EnsureConfigurable();
        if (item.Input?.Contract != null || item.Outcomes != null)
        {
            var definitions = NamedTypes.Definitions(Types);
            item = item with
            {
                Input = item.Input?.Pin(definitions) ?? throw new InvalidDataException("Missing input contract."),
                Outcomes = item.Outcomes == null ? null : WorkflowOutcome.Pin(item.Outcomes, definitions)
            };
        }
        ValidateCallable(item);
        if (!callables.TryAdd(item.Binding, item)) throw new InvalidDataException("duplicate_callable");
        AddResource(new Resource("workflow", item.Name, 1, item.Revision, item.Description) { Capabilities = item });
        RegisterTool(item.Binding);
    }

    internal void ValidateCallable(CallableWorkflow item)
    {
        if (!WorkflowDesign.Identifier(item.Name) || !WorkflowDesign.Identifier(item.Workflow) ||
            string.IsNullOrEmpty(item.Version) || item.Version.Length > 128 || !item.Version.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            string.IsNullOrWhiteSpace(item.Description) || item.Description.Length > 512 || item.Input == null || item.Outcomes == null ||
            item.Grants == null || item.Grants.Length > 128 || item.Grants.Any(g => string.IsNullOrEmpty(g) || !g.Contains('/') || g.Length > 192))
            throw new InvalidDataException("invalid_callable");
        item.Input.CheckSchema();
        {
            if (item.Input.Type != "schema") throw new InvalidDataException("Named outcomes require a schema-based input contract.");
            _ = WorkflowOutcome.Pin(item.Outcomes, new Dictionary<string, JsonElement>());
        }
        if (callables.TryGetValue(item.Binding, out var configured) && configured.Revision != item.Revision)
            throw new InvalidDataException("callable_conflict");
    }

    internal bool Available(CallableWorkflow item)
    {
        if (ShowExamples && Builtins.GetValueOrDefault(item.Workflow) == item.Version) return true;
        if (!Active.TryGetValue(item.Workflow, out var active) || !IsPublished(item.Workflow, item.Version) ||
            Revision(item.Version)?.Id != item.Workflow) return false;
        return ContractForVersion(item.Version)?.Binding != item.Binding || DesignFor(active)?.Callable != null;
    }

    public string PolicyRevision { get; private set; } = "";
    internal void SealPolicy(string? endpoint, ExecutionLimits limits)
    {
        var inputs = Resources.OrderBy(r => r.Type).ThenBy(r => r.Id).Select(r => new { r.Type, r.Id, r.Revision });
        sealedPolicy = true;
        PolicyRevision = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { inputs, endpoint, limits })));
    }

    internal ToolDescriptor? SelectedTool(WorkflowRow row)
    {
        var field = Activities.GetValueOrDefault(row.Kind)?.Configuration?.FirstOrDefault(f => f.ResourceType == "tool");
        if (field == null || row.Configuration?.GetValueOrDefault(field.Name) is not { ValueKind: JsonValueKind.String } value)
            return null;
        var key = value.GetString()!;
        return resources.GetValueOrDefault(key.StartsWith("command:", StringComparison.Ordinal) ? ("command", key[8..]) : ("tool", key))?.Capabilities as ToolDescriptor;
    }

    internal string? ToolRevision(string key) => TryCallable(key, out var callable) ? callable.Revision :
        resources.GetValueOrDefault(key.StartsWith("command:", StringComparison.Ordinal) ? ("command", key[8..]) : ("tool", key))?.Revision;

    internal PinnedToolContract? PinTool(WorkflowRow row)
    {
        if (SelectedTool(row) is not { } descriptor) return null;
        var field = Activities[row.Kind].Configuration!.Single(f => f.ResourceType == "tool");
        var key = row.Configuration![field.Name].GetString()!;
        var revision = ToolRevision(key)!;
        return new(key, revision, descriptor.InputSchema, descriptor.OutputSchema);
    }

    public IEnumerable<Resource> DiscoverTools(string owner)
    {
        foreach (var resource in Discover(owner))
        {
            if (resource.Capabilities is ToolDescriptor) yield return resource.Type == "command" ? resource with { Id = "command:" + resource.Id } : resource;

        }
    }

    public IEnumerable<Resource> Resources => resources.Values;
    public void AddResource(Resource resource, bool requiresExplicitGrant = false)
    {
        if (sealedPolicy || !resources.TryAdd((resource.Type, resource.Id), resource))
            throw new InvalidOperationException($"Resource registration failed: {resource.Type}/{resource.Id}");
        if (requiresExplicitGrant) explicitGrants.Add(resource.Type + "/" + resource.Id);
    }

    public IEnumerable<Resource> Discover(string owner) => Resources.Where(r => r.Capabilities is not CallableWorkflow callable || Available(callable)).Concat(ActiveContracts()
        .Where(c => (Active.GetValueOrDefault(c.Workflow) ?? (ShowExamples ? Builtins.GetValueOrDefault(c.Workflow) : null)) == c.Version && Available(c))
        .Select(c => new Resource("workflow", c.Name, 1, c.Revision, c.Description) { Capabilities = c })).Where(r => Permits(owner, r.Type + "/" + r.Id))
        .OrderByDescending(r => r.Type == "skill");

    internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Active = new();
    internal IReadOnlyDictionary<string, string> Builtins => definitions;
    internal bool ShowExamples { get; set; } = true;
    public bool Supports(string name) => definitions.ContainsKey(name);
    public IReadOnlyCollection<string> Names => Active.Keys.Concat(ShowExamples ? definitions.Keys : []).Distinct().Order().ToArray();
    private readonly Dictionary<string, string> definitions = new() { ["echo"] = "xin-echo-v2", ["confirm"] = "xin-confirm-v2" };
    public void Register(string name, string version)
    {
        EnsureConfigurable();
        definitions.Add(name, version);
    }
    public string Version(string name) => Active.TryGetValue(name, out var managed) ? managed : ShowExamples && definitions.TryGetValue(name, out var version) ? version : throw new ApiError(422, "unknown_workflow");
}
