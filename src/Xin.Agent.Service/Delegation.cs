using System.Net.Http.Headers;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;

namespace Xin.Agent.Service;

public sealed record ExternalContract(Uri Origin, string Create, string Status, string Result, string IdField,
    string StateField, string ResultField, string CompleteState, string FailedState, string? TokenEnvironment, bool IdempotentCreate = false,
    string? HumanOnlyState = null, string? CheckpointField = null, string? InputState = null, string? Respond = null, string? Cancel = null, string? CancelledState = null);

public sealed partial class Delegation : IDisposable
{
    private readonly HttpClient http;
    private readonly ExternalContract contract;
    public string Revision { get; }

    public Delegation(string path)
    {
        var config = Skills.ReadFile(path, 8192);
        contract = JsonSerializer.Deserialize<ExternalContract>(config, JsonSerializerOptions.Web) ?? throw new InvalidDataException("Missing endpoint");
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
        Revision = Convert.ToHexStringLower(SHA256.HashData(config));
        http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, MaxResponseHeadersLength = 16 })
        { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 16384 };
        if (contract.TokenEnvironment is { } variable)
        {
            var secret = Environment.GetEnvironmentVariable(variable) ?? throw new InvalidOperationException("Missing configured endpoint credential");
            ProtectedValues.Register(secret);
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
        db.ExternalReady(run.RunId, ProtectedValues.Redact(await FieldAsync(result, contract.ResultField, 8192, ct)));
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
public sealed class StartDelegation : CodeActivity
{
    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context) =>
        await context.GetRequiredService<Delegation>().StartAsync(context.GetRequiredService<RunStore>(),
            context.RootRun(), context.GetWorkflowInput<string>("prompt")!, context.CancellationToken);
}

public sealed partial class RunStore
{
    public void ObserveCheckpoint(string run, string? checkpoint) => Write(() =>
    {
        var prior = Scalar("SELECT checkpoint FROM remote_checkpoints WHERE run=$0", run) as string;
        if (prior == checkpoint) return 0;
        Exec("INSERT INTO remote_checkpoints VALUES($0,$1) ON CONFLICT(run) DO UPDATE SET checkpoint=excluded.checkpoint", run, checkpoint);
        Append(run, checkpoint == null ? "external.checkpoint_closed" : "external.human_required");
        return 0;
    });

    public object ExternalStatus(string owner, string run)
    {
        lock (sync)
        {
            Get(owner, run);
            return Rows<object>("""
                SELECT remote,revision,polls,checkpoint FROM external LEFT JOIN remote_checkpoints USING(run) WHERE run=$0
                """, r => new
            {
                externalId = r.IsDBNull(0) ? null : r.GetString(0),
                contractRevision = r.GetString(1),
                polls = r.GetInt32(2),
                humanOnlyCheckpoint = r.IsDBNull(3) ? null : r.GetString(3),
                historyComplete = false
            }, run)
                .SingleOrDefault() ?? throw new ApiError(404, "unknown_external_operation");
        }
    }

    public string CreateExternalIntent(string run, string revision) => Write(() =>
    {
        var key = Guid.NewGuid().ToString("N");
        if (Exec("""
            INSERT OR IGNORE INTO external(run,key,revision,polls,due) SELECT id,$1,$2,0,$3 FROM runs WHERE id=$0 AND state='running'
            """, run, key, revision, Now()) != 1)
            throw new InvalidOperationException("ambiguous_external_create");
        Append(run, "external.create_intent");
        return key;
    });

    public bool HasExternalIntent(string run)
    {
        lock (sync) return Scalar("SELECT key FROM external WHERE run=$0", run) != null;
    }

    public void ExternalAccepted(string run, string id) => Write(() =>
    {
        Exec("UPDATE external SET remote=$1 WHERE run=$0", run, id);
        Append(run, "external.accepted");
        return 0;
    });

    public (Run Run, string Id, string Revision)? DueExternal() => Write<(Run, string, string)?>(() =>
    {
        var work = Rows($"SELECT {Columns},remote,x.revision,polls FROM runs JOIN external x ON x.run=runs.id WHERE state='suspended' AND due<=$0 ORDER BY due LIMIT 1",
            r => (Run: ReadRun(r), Id: r.GetString(7), Revision: r.GetString(8), Polls: r.GetInt32(9)), Now()).SingleOrDefault();
        if (work.Run == null) return null;
        if (work.Polls >= 120 || DateTimeOffset.Parse(work.Run.CreatedAt) < DateTimeOffset.UtcNow.AddHours(-1))
        {
            Change(work.Run.RunId, "uncertain");
            return null;
        }
        var delay = Math.Min(30, 1 + work.Polls) + Random.Shared.NextDouble();
        Exec("UPDATE external SET polls=polls+1,due=$1 WHERE run=$0", work.Run.RunId, DateTimeOffset.UtcNow.AddSeconds(delay).ToString("O"));
        return (work.Run, work.Id, work.Revision);
    });

    public void ExternalCancelled(string run) => Write(() =>
    {
        if (Scalar("SELECT state FROM runs WHERE id=$0", run) as string != "suspended") return 0;
        Exec("INSERT OR IGNORE INTO remote_cancellations VALUES($0)", run);
        Append(run, "external.cancelled");
        Change(run, "cancelling");
        return 0;
    });

    public string CancellationOutcome(string run)
    {
        lock (sync)
        {
            if (KnownRemoteFailure(run)) return "failed";
            if (Scalar("SELECT run FROM remote_cancellations WHERE run=$0", run) != null) return "cancelled";
            return Ambiguous(run) ? "uncertain" : "cancelled";
        }
    }

    public void ExternalFailed(string run) => Write(() =>
    {
        if (Scalar("SELECT state FROM runs WHERE id=$0", run) as string != "suspended") return 0;
        Exec("INSERT OR IGNORE INTO external_failures VALUES($0)", run);
        Change(run, "cancelling");
        return 0;
    });

    public bool KnownRemoteFailure(string run)
    {
        lock (sync) return Scalar("SELECT run FROM external_failures WHERE run=$0", run) != null;
    }

    public void ExternalReady(string run, string value) => Write(() =>
    {
        if (Scalar("SELECT state FROM runs WHERE id=$0", run) as string != "suspended") return 0;
        Exec("UPDATE external SET value=$1 WHERE run=$0", run, value);
        Change(run, "resuming");
        return 0;
    });

    public string DelegatedResult(string run)
    {
        lock (sync) return Scalar("SELECT value FROM external WHERE run=$0", run) as string
            ?? throw new InvalidOperationException("missing_external_result");
    }
}
