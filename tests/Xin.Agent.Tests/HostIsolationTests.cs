using Microsoft.Data.Sqlite;
using Xin.Agent.Core;
using Xin.Agent.Hosting;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Xunit;

namespace Xin.Agent.Tests;

public sealed class HostIsolationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IncompatibleStateIsRejectedBeforeEitherDatabaseChanges(bool efDatabase)
    {
        var root = Directory.CreateTempSubdirectory();
        var database = Path.Combine(root.FullName, "elsa.db");
        var ledger = Path.Combine(root.FullName, "xin.db");
        try
        {
            File.WriteAllText(ledger, "existing ledger");
            if (efDatabase)
            {
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE __EFMigrationsHistory (MigrationId TEXT PRIMARY KEY)";
                command.ExecuteNonQuery();
            }
            var original = efDatabase ? File.ReadAllBytes(database) : null;
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => HostApplication.RunAsync([], settings: new Dictionary<string, string?>
            {
                ["XIN_STATE"] = root.FullName,
                ["XIN_RUNNER_TOKEN"] = Guid.NewGuid().ToString("N"),
                ["XIN_OPERATOR_TOKEN"] = Guid.NewGuid().ToString("N")
            }));
            Assert.Contains("fresh XIN_STATE", error.Message);
            Assert.Equal("existing ledger", File.ReadAllText(ledger));
            Assert.Equal(efDatabase, File.Exists(database));
            if (efDatabase) Assert.Equal(original, File.ReadAllBytes(database));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task IndependentHostsKeepCatalogsCredentialsAndAdmissionsSeparate()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var root = Directory.CreateTempSubdirectory();
        var hosts = new List<Task>();
        var delegation = new DelegationModule();
        var contract = Path.Combine(root.FullName, "endpoint.json");
        File.WriteAllText(contract, """
            {"origin":"http://127.0.0.1:8089","create":"/tasks","status":"/tasks/{id}","result":"/tasks/{id}/result",
             "idField":"id","stateField":"state","resultField":"result","completeState":"done","failedState":"failed","idempotentCreate":true}
            """);
        try
        {
            async Task<HttpClient> Start(string name)
            {
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                listener.Stop();
                var catalog = new Catalog();
                catalog.AddResource(new("test", name, 1, "v1", name));
                var token = Guid.NewGuid().ToString("N");
                var host = HostApplication.RunAsync([], capabilities: catalog, modules: [delegation],
                    principals: new(new(name, ExecutionRole.Runner), new(name + "-admin", ExecutionRole.Operator)),
                    settings: new Dictionary<string, string?>
                    {
                        ["XIN_STATE"] = Path.Combine(root.FullName, name),
                        ["XIN_EXTERNAL_CONTRACT"] = name == "first" ? contract : null,
                        ["XIN_PORT"] = port.ToString(),
                        ["XIN_RUNNER_TOKEN"] = token,
                        ["XIN_OPERATOR_TOKEN"] = Guid.NewGuid().ToString("N"),
                        ["XIN_EXAMPLE_WORKFLOWS"] = "1"
                    }, stoppingToken: stop.Token);
                hosts.Add(host);
                var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                while (!stop.IsCancellationRequested)
                {
                    if (host.IsCompleted) await host;
                    try
                    {
                        using var ready = await client.GetAsync("/health/ready", stop.Token);
                        if (ready.IsSuccessStatusCode) return client;
                    }
                    catch (HttpRequestException) { }
                    await Task.Delay(50, stop.Token);
                }
                throw new TimeoutException("Host readiness");
            }

            using var first = await Start("first");
            using var second = await Start("second");
            const string cancel = "/v1/runs/unknown/external/cancel";
            using var configured = await first.PostAsync(cancel, null, stop.Token);
            using var unconfigured = await second.PostAsync(cancel, null, stop.Token);
            Assert.Equal(HttpStatusCode.Forbidden, configured.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, unconfigured.StatusCode);
            var resources = await second.GetStringAsync("/v1/resources?type=test", stop.Token);
            Assert.Contains("second", resources);
            Assert.DoesNotContain("first", resources);
            using var submitted = await first.PostAsJsonAsync("/v1/runs", new
            {
                workflow = "confirm",
                input = new { prompt = "Wait" },
                idempotencyKey = "isolation"
            }, stop.Token);
            submitted.EnsureSuccessStatusCode();
            var run = (await submitted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetString();
            using var missing = await second.GetAsync("/v1/runs/" + run, stop.Token);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            second.DefaultRequestHeaders.Authorization = first.DefaultRequestHeaders.Authorization;
            using var denied = await second.GetAsync("/v1/runs", stop.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(hosts);
            root.Delete(true);
        }
    }
}
