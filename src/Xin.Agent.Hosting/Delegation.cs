using Xin.Agent.Core;
using Xin.Agent.Workflows;
using Xin.Agent.Persistence.Sqlite;
using System.Net.Http.Headers;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;

namespace Xin.Agent.Hosting;

public sealed record ExternalContract(Uri Origin, string Create, string Status, string Result, string IdField,
    string StateField, string ResultField, string CompleteState, string FailedState, string? TokenEnvironment, bool IdempotentCreate = false,
    string? HumanOnlyState = null, string? CheckpointField = null, string? InputState = null, string? Respond = null, string? Cancel = null, string? CancelledState = null);

public sealed partial class Delegation : IDisposable
{
    private readonly HttpClient http;
    private readonly ExternalContract contract;
    public string Revision { get; }

    public Delegation(string path, ProtectedValues secrets, IConfiguration config)
    {
        var bytes = Skills.ReadFile(path, 8192);
        contract = JsonSerializer.Deserialize<ExternalContract>(bytes, JsonSerializerOptions.Web) ?? throw new InvalidDataException("Missing endpoint");
        var origin = contract.Origin;
        if (!origin.IsAbsoluteUri || origin.UserInfo.Length > 0 || origin.PathAndQuery != "/" || origin.Fragment.Length > 0 ||
            !(origin.Scheme == "https" || origin.Scheme == "http" && System.Net.IPAddress.TryParse(origin.Host, out var ip) && System.Net.IPAddress.IsLoopback(ip)))
            throw new InvalidDataException("Invalid endpoint origin");
        ValidateRoute(contract.Create, false);
        ValidateRoute(contract.Status, true);
        ValidateRoute(contract.Result, true);
        if (new[] { contract.IdField, contract.StateField, contract.ResultField, contract.CompleteState, contract.FailedState }
            .Any(value => string.IsNullOrWhiteSpace(value) || value.Length > 128) || contract.CompleteState == contract.FailedState)
            throw new InvalidDataException("Invalid configured field or state");
        if (contract.Cancel != null) ValidateRoute(contract.Cancel, true);
        if ((contract.Cancel == null) != (contract.CancelledState == null) || contract.CancelledState != null &&
            (string.IsNullOrWhiteSpace(contract.CancelledState) || contract.CancelledState.Length > 128 ||
            new[] { contract.HumanOnlyState, contract.InputState, contract.FailedState, contract.CompleteState }.Contains(contract.CancelledState)))
            throw new InvalidDataException("Invalid remote cancellation mapping");
        if (contract.Respond != null) ValidateRoute(contract.Respond, true);
        if ((contract.InputState == null) != (contract.Respond == null) ||
            contract.InputState != null && (contract.InputState == contract.HumanOnlyState || contract.InputState == contract.CompleteState || contract.InputState == contract.FailedState) ||
            (contract.HumanOnlyState != null || contract.InputState != null) && contract.CheckpointField == null ||
            contract.HumanOnlyState != null && (contract.HumanOnlyState == contract.CompleteState || contract.HumanOnlyState == contract.FailedState))
            throw new InvalidDataException("Invalid human checkpoint mapping");
        Revision = Convert.ToHexStringLower(SHA256.HashData(bytes));
        http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, MaxResponseHeadersLength = 16 })
        { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 16384 };
        if (contract.TokenEnvironment != null || config["Delegation:Credential"] != null)
        {
            var secret = config["Delegation:Credential"] ?? config[contract.TokenEnvironment!] ?? throw new InvalidOperationException("Missing configured endpoint credential");
            secrets.Register(secret);
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        }
    }

    private static void ValidateRoute(string route, bool needsId)
    {
        if (string.IsNullOrEmpty(route) || !route.StartsWith('/') || route.StartsWith("//") || route.Length > 256 ||
            route.Contains("..") || route.Replace("{id}", "").Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '/')) ||
            route.Split("{id}").Length != (needsId ? 2 : 1))
            throw new InvalidDataException("Invalid configured operation path");
    }

    public async Task StartAsync(RunStore db, string run, string prompt, CancellationToken ct)
    {
        db.DemandResource(run, "endpoint", "delegation");
        var key = db.CreateExternalIntent(run, Revision);
        async Task<string> Create()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, contract.Create)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { input = prompt, correlationId = run }), Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Idempotency-Key", key);
            return await FieldAsync(request, contract.IdField, 128, ct);
        }
        string externalId;
        try { externalId = await Create(); }
        catch (Exception e) when (contract.IdempotentCreate && !ct.IsCancellationRequested && e is HttpRequestException or TaskCanceledException)
        {
            // A configured idempotent create must retain the key through this immediate retry.
            externalId = await Create();
        }
        if (!externalId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') || externalId.Length == 0)
            throw new InvalidDataException("Invalid external identifier");
        db.ExternalAccepted(run, externalId);
    }

    public async Task Poll(RunStore db, Run run, string id, CancellationToken ct)
    {
        using var status = new HttpRequestMessage(HttpMethod.Get, contract.Status.Replace("{id}", id));
        using var document = await JsonAsync(status, ct);
        var state = Fields.Text(document.RootElement, contract.StateField, 128) ?? throw new InvalidDataException("Missing external state");
        if (contract.HumanOnlyState != null && state == contract.HumanOnlyState)
        {
            var checkpoint = Fields.Text(document.RootElement, contract.CheckpointField!, 128);
            if (string.IsNullOrEmpty(checkpoint) || !checkpoint.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                throw new InvalidDataException("Invalid checkpoint identity");
            db.ObserveCheckpoint(run.RunId, checkpoint);
            return;
        }
        db.ObserveCheckpoint(run.RunId, null);
        if (state == contract.CancelledState) { db.ExternalCancelled(run.RunId); return; }
        if (state == contract.FailedState) { db.ExternalFailed(run.RunId); return; }
        if (state != contract.CompleteState) return;
        using var result = new HttpRequestMessage(HttpMethod.Get, contract.Result.Replace("{id}", id));
        db.ExternalReady(run.RunId, db.Catalog.Secrets.Redact(await FieldAsync(result, contract.ResultField, 8192, ct)));
    }

    private async Task<string> FieldAsync(HttpRequestMessage request, string field, int max, CancellationToken ct)
    {
        using var json = await JsonAsync(request, ct);
        return Fields.Text(json.RootElement, field, max) ?? throw new InvalidDataException("Missing configured response field");
    }

    private async Task<JsonDocument> JsonAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("external_http_error");
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
    }

    public void Dispose() => http.Dispose();
}

[Activity("Xin")]
[Elsa.Workflows.Activities.Flowchart.Attributes.FlowNode("Done")]
public sealed class StartDelegation : ModuleActivity<string, string>
{
    protected override async ValueTask<(string Result, string Outcome)> Evaluate(ActivityExecutionContext context, string input)
    {
        await context.GetRequiredService<Delegation>().StartAsync(context.GetRequiredService<RunStore>(),
            context.ExecutionRunId(), input, OperationTokens.Token(context));
        return ("accepted", "Done");
    }
}

[Activity("Xin")]
public sealed class WaitForDelegation : ReceiptWait
{
    protected override string Source => "delegate";
}
