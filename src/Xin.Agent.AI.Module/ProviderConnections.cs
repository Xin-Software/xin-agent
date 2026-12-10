using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Xin.Agent.Core;

namespace Xin.Agent.AI;

internal sealed class ConnectionCapabilities(INamedInferenceProvider provider, bool authenticated) : IWorkflowResourceValidation
{
    public string ProviderType => provider.Id;
    public bool Authenticated => authenticated;
    public bool SupportsReasoning => provider.SupportsReasoning;
    public string? Validate(WorkflowRow row)
    {
        if ((row.ReasoningEffort != null || row.InferenceSettings?.ContainsKey("reasoningEffort") == true) && !SupportsReasoning) return "This connection does not support reasoning effort.";
        if (!string.IsNullOrEmpty(row.Model) && !row.Model.Contains("{{", StringComparison.Ordinal))
        {
            if (!ProviderConnections.ModelId(row.Model)) return "Invalid model identifier.";
            if (row.Tools is { Length: > 0 } && provider.DisableReasoningWithTools(row.Model) && row.ReasoningEffort is not (null or "none") &&
                !row.ReasoningEffort.Contains("{{", StringComparison.Ordinal)) return "This model requires reasoning effort none when using tools.";
            try { provider.PrepareOptions(row.Model, row.ProviderOptions ?? []); }
            catch (InvalidDataException) { return "Unsupported provider options for this model."; }
        }
        return null;
    }
}

internal sealed record Connection(string Name, INamedInferenceProvider Adapter, Uri Endpoint, string? Credential, string? Secret)
{
    internal bool Authenticated => Credential == null || Secret != null;
    internal Resource Resource => new("provider", Name, 1, Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes($"{Adapter.Id}/{Endpoint.AbsoluteUri}/{Credential}"))), "Named inference connection")
    { Capabilities = new ConnectionCapabilities(Adapter, Authenticated) };
}

internal sealed class ProviderConnections : IModelDiscovery, IDisposable
{
    private readonly Dictionary<string, Connection> connections = new(StringComparer.Ordinal);
    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient directory = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 512 * 1024 };
    private readonly ProtectedValues secrets;
    private readonly Dictionary<string, (DateTimeOffset At, object Models)> discovery = [];
    private sealed record Entry(IChatClient Client) { public int Uses; public long Touched; }
    private readonly Dictionary<(string, string), Entry> clients = [];
    private long clock;

    public ProviderConnections(IConfiguration config, IEnumerable<IInferenceProvider> providers, ProtectedValues secrets)
    {
        this.secrets = secrets;
        var adapters = providers.OfType<INamedInferenceProvider>().ToDictionary(p => p.Id);
        foreach (var section in config.GetSection("Connections").GetChildren())
        {
            var type = section["type"];
            var key = section["credential"];
            if (type == null || !adapters.TryGetValue(type, out var adapter) || adapter.UsesApiKey != (key != null))
                throw new InvalidDataException($"Invalid providers.{section.Key}.type or credential reference.");
            var url = section["base_url"] ?? adapter.DefaultEndpoint.AbsoluteUri;
            if (!Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out var uri) || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" ||
                uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback))
                throw new InvalidDataException($"Invalid providers.{section.Key} type, endpoint or credential reference.");
            if (uri.AbsolutePath == "/") uri = new(uri, "v1/");
            connections.Add(section.Key, new(section.Key, adapter, uri, key, section["secret"]));
        }
    }
    internal void Register(Catalog catalog)
    {
        foreach (var connection in connections.Values)
        {
            catalog.Secrets.Register(connection.Secret);
            catalog.AddResource(connection.Resource);
        }
    }

    internal static bool ModelId(string? model) => model is { Length: > 0 and <= 128 } && model.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/');

    internal bool NativeSchema(string name, string model) => connections.TryGetValue(name, out var c) && c.Adapter.Describe(model).StructuredOutput == "supported";
    internal bool Streaming(string name, string model) => connections.TryGetValue(name, out var c) && c.Adapter.Describe(model).Streaming == "supported";

    internal GuardedClient Open(string name, string model, int output, int contextBytes, string? reasoning, float? temperature, Dictionary<string, JsonElement>? providerOptions,
        string run, IResourceUse resources, IResourceAccounting accounting, Action<string> recordBinding)
    {
        resources.DemandResource(run, "provider", name);
        if (!connections.TryGetValue(name, out var connection)) throw new InvalidDataException("unknown_provider_connection");
        if (!connection.Authenticated) throw new InvalidDataException("provider_authentication_required");
        if (!ModelId(model) || output is < 1 or > 16384 || contextBytes is < 256 or > ExecutionLimits.MaximumContextBytes ||
            temperature is < 0 or > 2 || reasoning != null && (!connection.Adapter.SupportsReasoning || reasoning is not ("low" or "medium" or "high" or "none")))
            throw new InvalidDataException("invalid_model_settings");
        var configure = connection.Adapter.PrepareOptions(model, providerOptions ?? []);
        resources.RecordResource(run, connection.Resource);
        recordBinding(connection.Resource.Revision);
        lock (clients)
        {
            var key = (name, model);
            if (!clients.TryGetValue(key, out var entry))
            {
                if (clients.Count >= 32)
                {
                    var victim = clients.Where(pair => pair.Value.Uses == 0).OrderBy(pair => pair.Value.Touched).FirstOrDefault();
                    if (victim.Value == null) throw new InvalidOperationException("provider_client_capacity");
                    clients.Remove(victim.Key);
                    victim.Value.Client.Dispose();
                }
                var client = connection.Adapter.Connect(model, connection.Endpoint, connection.Secret, http);
                clients.Add(key, entry = new(client));
            }
            entry.Uses++;
            entry.Touched = ++clock;
            return new(entry.Client, accounting, run, output, Math.Max(16384, contextBytes + 256), contextBytes,
                () => { lock (clients) entry.Uses--; }, temperature, reasoning,
                connection.Adapter.DisableReasoningWithTools(model), configure);
        }
    }

    public async Task<object> List(string name, bool refresh, CancellationToken ct)
    {
        if (!connections.TryGetValue(name, out var c)) throw new ApiError(404, "unknown_provider_connection");
        if (!c.Authenticated) return new { provider = name, status = "authentication_required", models = Array.Empty<object>() };
        lock (discovery)
            if (!refresh && discovery.TryGetValue(name, out var cached) && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromMinutes(10)) return cached.Models;
        try
        {
            var ids = await c.Adapter.DiscoverModels(c.Endpoint, c.Secret, directory, ct);
            if (ids == null) return new { provider = name, status = "unsupported", models = Array.Empty<object>() };
            var models = ids.Take(256).Where(ModelId).Distinct().Select(id =>
            {
                secrets.Reject(id);
                return new { id, capabilities = c.Adapter.Describe(id) };
            }).ToArray();
            var result = new { provider = name, status = "available", models };
            lock (discovery) discovery[name] = (DateTimeOffset.UtcNow, result);
            return result;
        }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        { return new { provider = name, status = "authentication_rejected", models = Array.Empty<object>() }; }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or KeyNotFoundException)
        { return new { provider = name, status = "unavailable", models = Array.Empty<object>() }; }
    }
    public void Dispose()
    {
        lock (clients)
        {
            foreach (var e in clients.Values) e.Client.Dispose();
            clients.Clear();
        }
        http.Dispose();
        directory.Dispose();
    }
}
