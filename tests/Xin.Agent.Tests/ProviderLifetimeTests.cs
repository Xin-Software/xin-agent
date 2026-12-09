using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Xin.Agent.AI;
using Xin.Agent.Hosting;
using Xunit;

namespace Xin.Agent.Tests;

public sealed class ProviderLifetimeTests
{
    private sealed class CountingProvider : IInferenceProvider
    {
        public string Id => "probe";
        public readonly ConcurrentDictionary<string, int> Created = new();
        public int Disposed;
        public string DefaultModel(string alias) => alias;
        public (Func<IChatClient>, string) Prepare(ModelConfig profile) => (() =>
        {
            Created.AddOrUpdate(profile.Id, 1, (_, count) => count + 1);
            if (profile.Id == "default") throw new InvalidOperationException("factory_error");
            return new Client(this);
        }, "");
    }

    private sealed class Client(CountingProvider provider) : IChatClient
    {
        public void Dispose() => Interlocked.Increment(ref provider.Disposed);
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")) { Usage = new() { InputTokenCount = 4, OutputTokenCount = 1 } });
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task DiscoveryFailureAndParallelUseRespectProviderLifetime()
    {
        var root = Directory.CreateTempSubdirectory();
        var workflows = root.CreateSubdirectory("workflows");
        foreach (var alias in new[] { "default", "review" })
            File.WriteAllText(Path.Combine(workflows.FullName, alias + ".json"), JsonSerializer.Serialize(new
            {
                definitionId = alias,
                version = 1,
                root = new { id = "infer", version = 1, type = "Xin.Inference", modelAlias = new { typeName = "String", expression = new { type = "Literal", value = alias } } }
            }));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var provider = new CountingProvider();
        var token = Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var host = HostApplication.RunAsync([], modules: [new AiModule(provider)], settings: new Dictionary<string, string?>
        {
            ["XIN_STATE"] = root.FullName,
            ["XIN_PORT"] = port.ToString(),
            ["XIN_PROVIDER"] = provider.Id,
            ["XIN_RUNNER_TOKEN"] = token,
            ["XIN_OPERATOR_TOKEN"] = Guid.NewGuid().ToString("N"),
            ["XIN_EXECUTION_SLOTS"] = "2",
            ["XIN_EXAMPLE_WORKFLOWS"] = "0"
        }, stoppingToken: stop.Token);
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            while (true)
            {
                if (host.IsCompleted) await host;
                try { using var ready = await client.GetAsync("/health/ready", stop.Token); if (ready.IsSuccessStatusCode) break; }
                catch (HttpRequestException) { }
                await Task.Delay(50, stop.Token);
            }
            var resources = await client.GetStringAsync("/v1/resources?type=model", stop.Token);
            Assert.Contains("review", resources);
            Assert.Empty(provider.Created);
            async Task<string> Run(string workflow)
            {
                using var reply = await client.PostAsJsonAsync("/v1/runs", new { workflow, input = new { prompt = "hello" }, idempotencyKey = Guid.NewGuid().ToString("N") }, stop.Token);
                reply.EnsureSuccessStatusCode();
                var run = (await reply.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetString();
                while (true)
                {
                    var state = (await client.GetFromJsonAsync<JsonElement>("/v1/runs/" + run, stop.Token)).GetProperty("state").GetString()!;
                    if (state is not ("queued" or "running")) return state;
                    await Task.Delay(20, stop.Token);
                }
            }
            Assert.Equal("failed", await Run("default"));
            Assert.Equal("failed", await Run("default"));
            Assert.Equal(1, provider.Created["default"]);
            Assert.False(provider.Created.ContainsKey("review"));
            Assert.Equal(new[] { "completed", "completed" }, await Task.WhenAll(Run("review"), Run("review")));
            Assert.Equal(1, provider.Created["review"]);
            Assert.Equal(0, provider.Disposed);
        }
        finally
        {
            await stop.CancelAsync();
            await host;
            root.Delete(true);
        }
        Assert.Equal(1, provider.Disposed);
    }
}
