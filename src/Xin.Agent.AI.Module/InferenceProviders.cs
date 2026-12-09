using Xin.Agent.Core;
using Microsoft.Extensions.Configuration;
using System.ClientModel;
using System.Net.Http.Headers;
using System.Text.Json;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using OpenAI;

namespace Xin.Agent.AI;

public sealed record InferenceCapabilities(string ToolCalling = "model-dependent", string StructuredOutput = "model-dependent",
    string Reasoning = "model-dependent", string Streaming = "unknown", int? ContextTokens = null,
    string UsageReporting = "unknown", string Session = "client-managed");

public interface IInferenceProvider
{
    string Id { get; }
    InferenceCapabilities Describe(string model) => new();
    string? DefaultCredential => null;
    string DefaultModel(string alias) => "";
    (Func<IChatClient> CreateClient, string RevisionSuffix) Prepare(ModelConfig profile);
}

internal sealed class FixtureProvider : IInferenceProvider
{
    public string Id => "fixture";
    public InferenceCapabilities Describe(string model) => new("fixture", "fixture", "unsupported", "unsupported", UsageReporting: "synthetic");
    public string DefaultModel(string alias) => "fixture-" + alias;
    public (Func<IChatClient>, string) Prepare(ModelConfig profile)
    {
        if (profile.CredentialEnvironment != null || profile.SimulatorPort != null)
            throw new InvalidDataException("Unexpected fixture credential or endpoint");
        return (() => new FixtureClient(), "");
    }
}

public interface INamedInferenceProvider : IInferenceProvider
{
    Uri DefaultEndpoint { get; }
    bool UsesApiKey { get; }
    IChatClient Connect(string model, Uri endpoint, string? key, HttpClient transport);
    Task<IReadOnlyList<string>?> DiscoverModels(Uri endpoint, string? key, HttpClient http, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>?>(null);
    Action<ChatOptions>? PrepareOptions(string model, IReadOnlyDictionary<string, JsonElement> options) =>
        options.Count == 0 ? null : throw new InvalidDataException("unsupported_provider_options");
    bool SupportsReasoning => false;
    bool DisableReasoningWithTools(string model) => false;
}

internal abstract class ChatCompletionsProvider
{
    public async Task<IReadOnlyList<string>?> DiscoverModels(Uri endpoint, string? key, HttpClient http, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(endpoint, "models"));
        if (key != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        return doc.RootElement.GetProperty("data").EnumerateArray().Take(256)
            .Select(m => m.GetProperty("id").GetString()).OfType<string>().ToArray();
    }

    public IChatClient Connect(string model, Uri endpoint, string? key, HttpClient transport) =>
        Client(model, key ?? "ollama", endpoint, transport);

    internal static IChatClient Client(string model, string key, Uri? endpoint, HttpClient? http = null)
    {
        var options = new OpenAIClientOptions { RetryPolicy = new ClientRetryPolicy(0) };
        if (http != null) options.Transport = new HttpClientPipelineTransport(http);
        if (endpoint != null) options.Endpoint = endpoint;
        return new OpenAIClient(new ApiKeyCredential(key), options).GetChatClient(model).AsIChatClient();
    }
}

internal sealed class OllamaProvider(IConfiguration config) : ChatCompletionsProvider, INamedInferenceProvider
{
    public Uri DefaultEndpoint => new("http://127.0.0.1:11434/v1/");
    public bool UsesApiKey => false;
    public string Id => "ollama";
    public InferenceCapabilities Describe(string model) => new(Streaming: "supported", UsageReporting: "reported");
    public (Func<IChatClient>, string) Prepare(ModelConfig profile)
    {
        if (profile.CredentialEnvironment != null || profile.SimulatorPort != null)
            throw new InvalidDataException("Ollama requires a local endpoint without credentials");
        if (!int.TryParse(config["XIN_OLLAMA_PORT"] ?? "11434", out var port) || port is < 1 or > 65535)
            throw new InvalidDataException("Invalid XIN_OLLAMA_PORT");
        return (() => Client(profile.Model, "ollama", new Uri($"http://127.0.0.1:{port}/v1/")), $"/loopback/{port}");
    }
}

internal sealed class OpenAIProvider(ProtectedValues secrets, IConfiguration config) : ChatCompletionsProvider, INamedInferenceProvider
{
    public Uri DefaultEndpoint => new("https://api.openai.com/v1/");
    public bool UsesApiKey => true;
    public bool SupportsReasoning => true;
    public bool DisableReasoningWithTools(string model) => model == "gpt-6-luna";
    public string Id => "openai";
    public InferenceCapabilities Describe(string model) => new(Reasoning: model == "gpt-6-luna" ? "disabled-with-tools" : "model-dependent", Streaming: "supported", UsageReporting: "reported");
    public string DefaultCredential => "OPENAI_API_KEY";
    public (Func<IChatClient>, string) Prepare(ModelConfig profile)
    {
        string key;
        Uri? endpoint = null;
        if (profile.SimulatorPort is { } port)
        {
            if (port is < 1 or > 65535 || profile.CredentialEnvironment != null)
                throw new InvalidDataException("Simulator must use a loopback port and no credential reference");
            key = "offline-simulator";
            endpoint = new($"http://127.0.0.1:{port}/v1");
        }
        else
        {
            var qualified = config["XIN_QUALIFIED_MODELS"]?.Split(',', StringSplitOptions.TrimEntries);
            if (qualified?.Contains(profile.Model) != true || string.IsNullOrEmpty(profile.CredentialEnvironment))
                throw new InvalidDataException("OpenAI requires a qualified model and credential reference");
            key = config[profile.CredentialEnvironment] ?? "";
            if (string.IsNullOrWhiteSpace(key)) throw new InvalidDataException("Missing OpenAI credential");
            secrets.Register(key);
        }
        return (CreateClient, "");

        IChatClient CreateClient()
        {
            var client = Client(profile.Model, key, endpoint);
            if (profile.Model == "gpt-6-luna")
                client = client.AsBuilder().ConfigureOptions(options =>
                {
                    if (options.Tools is { Count: > 0 }) options.Reasoning = new() { Effort = ReasoningEffort.None };
                }).Build();
            return client;
        }
    }
}
