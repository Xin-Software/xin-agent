using System.ClientModel;
using System.ClientModel.Primitives;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Microsoft.Extensions.AI;
using OpenAI;
using Xin.Agent.Service;

namespace Xin.Agent.AI;

internal sealed record Model(Resource Resource, IChatClient Client, int OutputCap, int InputCap, int ContextBytes);
internal sealed record ModelConfig(string Id, string Provider, string Model, string[] Workflows,
    string? CredentialEnvironment = null, int OutputCap = 256, int InputCap = 16384, int ContextBytes = 12000,
    int? SimulatorPort = null);

internal sealed class Models : IDisposable
{
    private readonly Dictionary<string, Model> entries = new();
    public Models(string mode)
    {
        var primary = Environment.GetEnvironmentVariable("XIN_MODEL");
        var reviewer = Environment.GetEnvironmentVariable("XIN_REVIEW_MODEL") ?? primary;
        string[] qualified = Environment.GetEnvironmentVariable("XIN_QUALIFIED_MODELS")?.Split(',', StringSplitOptions.TrimEntries) ?? [];
        string[] workflows = ["agent", "workspace-agent"];
        Add(new("default", mode, primary ?? (mode == "fixture" ? "fixture-default" : ""), workflows,
            mode == "openai" ? "OPENAI_API_KEY" : null));
        Add(new("review", mode, reviewer ?? (mode == "fixture" ? "fixture-review" : ""), workflows,
            mode == "openai" ? "OPENAI_API_KEY" : null, 128));
        if (Environment.GetEnvironmentVariable("XIN_MODEL_PROFILES") is { } file)
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };
            var profiles = JsonSerializer.Deserialize<ModelConfig[]>(Skills.ReadFile(file, 16384), options);
            if (profiles == null || profiles.Length > 16) throw new InvalidDataException("Invalid model profile catalogue");
            foreach (var profile in profiles) Add(profile);
        }
        Catalog.AddResource(new Resource("tool", "service_name", 1, "v1", "Read the service name"));

        void Add(ModelConfig p)
        {
            if (string.IsNullOrWhiteSpace(p.Id) || p.Id.Length > 64 || !p.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
                p.Provider is not ("fixture" or "openai" or "ollama") || string.IsNullOrWhiteSpace(p.Model) || p.Model.Length > 128 ||
                p.Workflows is not { Length: > 0 and <= 32 } || p.Workflows.Any(w => string.IsNullOrEmpty(w) || w.Length > 64 || !w.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) ||
                p.InputCap is < 512 or > 1048576 || p.OutputCap is < 1 or > 16384 ||
                p.ContextBytes < 256 || p.ContextBytes > p.InputCap - 256 || entries.ContainsKey(p.Id))
                throw new InvalidDataException("Invalid model profile or limits");
            IChatClient client;
            int? ollamaPort = null;
            if (p.Provider is "openai" or "ollama")
            {
                var sdk = new OpenAIClientOptions { RetryPolicy = new ClientRetryPolicy(0) };
                string key;
                if (p.Provider == "ollama")
                {
                    if (p.SimulatorPort != null || p.CredentialEnvironment != null)
                        throw new InvalidDataException("Ollama profiles use the local service endpoint without credentials");
                    if (!int.TryParse(Environment.GetEnvironmentVariable("XIN_OLLAMA_PORT") ?? "11434", out var localPort) || localPort is < 1 or > 65535)
                        throw new InvalidDataException("XIN_OLLAMA_PORT must be between 1 and 65535");
                    ollamaPort = localPort;
                    sdk.Endpoint = new Uri($"http://127.0.0.1:{localPort}/v1/");
                    key = "ollama"; // The SDK requires a value; local Ollama ignores it.
                }
                else if (p.SimulatorPort is { } port)
                {
                    if (port is < 1 or > 65535 || p.CredentialEnvironment != null) throw new InvalidDataException("Simulator must use a loopback port and no credential reference");
                    sdk.Endpoint = new Uri($"http://127.0.0.1:{port}/v1");
                    key = "offline-simulator";
                }
                else
                {
                    if (!qualified.Contains(p.Model) || string.IsNullOrEmpty(p.CredentialEnvironment))
                        throw new InvalidDataException("OpenAI requires an explicitly qualified model and credential environment reference");
                    key = Environment.GetEnvironmentVariable(p.CredentialEnvironment) ?? "";
                    if (string.IsNullOrWhiteSpace(key)) throw new InvalidDataException("Missing OpenAI credential");
                    ProtectedValues.Register(key);
                }
                client = new OpenAIClient(new ApiKeyCredential(key), sdk).GetChatClient(p.Model).AsIChatClient();
                if (p.Provider == "openai" && p.Model == "gpt-6-luna")
                {
                    client = client.AsBuilder().ConfigureOptions(options =>
                    {
                        // Luna's Chat Completions endpoint requires reasoning disabled when functions are advertised.
                        if (options.Tools is { Count: > 0 })
                            options.Reasoning = new() { Effort = ReasoningEffort.None };
                    }).Build();
                }
            }
            else
            {
                if (p.SimulatorPort != null || p.CredentialEnvironment != null) throw new InvalidDataException("Unexpected fixture credential or endpoint");
                client = new FixtureClient();
            }
            // Preserve existing checkpoint bindings for the original unmodified aliases.
            var identity = (p.Id is "default" or "review") ? $"{p.Provider}/{p.Model}/{p.OutputCap}/v1" : JsonSerializer.Serialize(p);
            if (ollamaPort != null) identity += $"/loopback/{ollamaPort}";
            var revision = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            var resource = new Resource("model", p.Id, 1, revision, $"{p.Provider} model with {p.OutputCap} completion token limit");
            entries.Add(p.Id, new(resource, client, p.OutputCap, p.InputCap, p.ContextBytes));
            if (!Catalog.Resources.Any(r => r.Type == "provider" && r.Id == p.Provider))
                Catalog.AddResource(new Resource("provider", p.Provider, 1, "v1", "Configured inference adapter"));
            Catalog.AddResource(resource);
            Catalog.Models.Add(new(p.Id, p.Provider, p.Model, revision, p.Workflows));
        }
    }

    public Model Resolve(string alias) => entries.TryGetValue(alias, out var model) ? model : throw new InvalidOperationException("unknown_model");
    public void Dispose() { foreach (var model in entries.Values) model.Client.Dispose(); }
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
        var store = context.GetRequiredService<RunStore>();
        AgentProfile? profile = null;
        if (Fields.Text(selection, "profile", 64) is { } profileId)
        {
            var selected = context.GetRequiredService<Profiles>().Resolve(profileId);
            profile = selected.Profile;
            store.RecordResource(context.RootRun(), selected.Resource);
        }
        var alias = Fields.Text(selection, "model", 64) ?? profile?.Model ?? "default";
        var model = context.GetRequiredService<Models>().Resolve(alias);
        var text = Fields.Text(selection, "prompt", 4096) ?? throw new InvalidOperationException("missing_prompt");
        if (profile?.Instructions is { } instructions) text = instructions + "\n\n" + text;
        if ((Fields.Text(selection, "skill", 64) ?? profile?.Skill) is { } id)
        {
            var skill = context.GetRequiredService<Skills>().Read(id);
            store.RecordResource(context.RootRun(), skill.Resource);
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
