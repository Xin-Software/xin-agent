using Xin.Agent.Core;
using Xin.Agent.Workflows;
using Microsoft.Extensions.Configuration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Microsoft.Extensions.AI;

namespace Xin.Agent.AI;

internal sealed record Model(Resource Resource, Lazy<IChatClient> Client, int OutputCap, int InputCap, int ContextBytes)
{
    internal GuardedClient Open(string run, IResourceUse resources, IResourceAccounting accounting)
    {
        resources.RecordResource(run, Resource);
        return new(Client.Value, accounting, run, OutputCap, InputCap, ContextBytes);
    }
}
public sealed record ModelConfig(string Id, string Provider, string Model, string[] Workflows,
    string? CredentialEnvironment = null, int OutputCap = 256, int InputCap = 16384, int ContextBytes = 12000,
    int? SimulatorPort = null);

internal sealed class Models : IDisposable
{
    private readonly Dictionary<string, Model> entries = new();
    public Models(string mode, Catalog catalog, IConfiguration config, IEnumerable<IInferenceProvider> registrations)
    {
        var providers = registrations.ToDictionary(p => p.Id, StringComparer.Ordinal);
        if (!providers.TryGetValue(mode, out var selected)) throw new InvalidDataException("Unknown XIN_PROVIDER");
        var primary = config["XIN_MODEL"];
        var reviewer = config["XIN_REVIEW_MODEL"] ?? primary;
        string[] workflows = ["agent", "workspace-agent"];
        if (config["Installed"] != "true" || config["XIN_PROVIDER"] != null)
        {
            Add(new("default", mode, primary ?? selected.DefaultModel("default"), workflows,
                selected.DefaultCredential));
            Add(new("review", mode, reviewer ?? selected.DefaultModel("review"), workflows,
                selected.DefaultCredential, 128));
        }
        if (config["XIN_MODEL_PROFILES"] is { } file)
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };
            var profiles = JsonSerializer.Deserialize<ModelConfig[]>(Skills.ReadFile(file, 16384), options);
            if (profiles == null || profiles.Length > 16) throw new InvalidDataException("Invalid model profile catalogue");
            foreach (var profile in profiles) Add(profile);
        }
        catalog.AddResource(new Resource("tool", "service_name", 1, "v1", "Read the service name"));

        void Add(ModelConfig p)
        {
            if (string.IsNullOrWhiteSpace(p.Id) || p.Id.Length > 64 || !p.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
                (p.Provider == null || !providers.ContainsKey(p.Provider)) || string.IsNullOrWhiteSpace(p.Model) || p.Model.Length > 128 ||
                p.Workflows is not { Length: > 0 and <= 32 } || p.Workflows.Any(w => string.IsNullOrEmpty(w) || w.Length > 64 || !w.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) ||
                p.InputCap is < 512 or > 1048576 || p.OutputCap is < 1 or > 16384 ||
                p.ContextBytes < 256 || p.ContextBytes > p.InputCap - 256 || entries.ContainsKey(p.Id))
                throw new InvalidDataException("Invalid model profile or limits");
            var provider = providers[p.Provider];
            var (createClient, binding) = provider.Prepare(p);
            // Preserve existing checkpoint bindings for the original unmodified aliases.
            var identity = (p.Id is "default" or "review") ? $"{p.Provider}/{p.Model}/{p.OutputCap}/v1" : JsonSerializer.Serialize(p);
            identity += binding;
            var revision = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            var resource = new Resource("model", p.Id, 1, revision, $"{p.Provider} model with {p.OutputCap} completion token limit") { Capabilities = provider.Describe(p.Model) };
            entries.Add(p.Id, new(resource, new Lazy<IChatClient>(createClient), p.OutputCap, p.InputCap, p.ContextBytes));
            if (!catalog.Resources.Any(r => r.Type == "provider" && r.Id == p.Provider))
                catalog.AddResource(new Resource("provider", p.Provider, 1, "v1", "Configured inference adapter"));
            catalog.AddResource(resource);
            catalog.RegisterModel(new(p.Id, p.Provider, p.Model, revision, p.Workflows));
        }
    }

    public Model Resolve(string alias) => entries.TryGetValue(alias, out var model) ? model : throw new InvalidOperationException("unknown_model");
    public void Dispose()
    {
        foreach (var model in entries.Values)
            if (model.Client.IsValueCreated) model.Client.Value.Dispose();
    }
}

[Activity("Xin")]
public sealed class SelectResources : CodeActivity
{
    protected override void Execute(ActivityExecutionContext context)
    {
        var prompt = context.GetWorkflowInput<string>("prompt")!;
        using var document = JsonDocument.Parse(prompt);
        var selection = document.RootElement;
        Fields.Object(selection, "model", "skill", "prompt", "profile");
        var store = context.GetRequiredService<IResourceUse>();
        AgentProfile? profile = null;
        if (Fields.Text(selection, "profile", 64) is { } profileId)
        {
            var selected = context.GetRequiredService<Profiles>().Resolve(profileId);
            profile = selected.Profile;
            store.RecordResource(context.ExecutionRunId(), selected.Resource);
        }
        var alias = Fields.Text(selection, "model", 64) ?? profile?.Model ?? "default";
        var model = context.GetRequiredService<Models>().Resolve(alias);
        var text = Fields.Text(selection, "prompt", 4096) ?? throw new InvalidOperationException("missing_prompt");
        if (profile?.Instructions is { } instructions) text = instructions + "\n\n" + text;
        if ((Fields.Text(selection, "skill", 64) ?? profile?.Skill) is { } id)
        {
            var skill = context.GetRequiredService<Skills>().Read(id);
            store.RecordResource(context.ExecutionRunId(), skill.Resource);
            text = skill.Content + "\n\n" + text;
        }
        context.WorkflowExecutionContext.Output["model"] = model.Resource.Id;
        context.WorkflowExecutionContext.Output["prompt"] = text;
    }
}

[Activity("Xin")]
public sealed class CollectResults : CodeActivity
{
    protected override void Execute(ActivityExecutionContext context)
    {
        var output = context.WorkflowExecutionContext.Output;
        output["result"] = JsonSerializer.Serialize(new { draft = output["draft"], review = output["review"] });
    }
}
