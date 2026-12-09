using System.Net;
using System.Text;
using System.Text.Json;

namespace Xin.Agent.Service;

public sealed partial class Delegation
{
    public async Task<IResult> Respond(HttpContext ctx, RunStore db, string id)
    {
        if (ctx.Items["operator"] is not true) throw new ApiError(403, "operator_required");
        if (contract.Respond == null || contract.InputState == null || contract.CheckpointField == null)
            throw new ApiError(403, "external_input_disabled");
        using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
        var data = doc.RootElement;
        Fields.Object(data, "checkpoint", "response", "idempotencyKey");
        var checkpoint = Fields.Text(data, "checkpoint", 128);
        if (string.IsNullOrEmpty(checkpoint) || !checkpoint.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ApiError(422, "invalid_checkpoint");
        var answer = Fields.Text(data, "response", 2048) ?? throw new ApiError(422, "missing_response");
        ProtectedValues.Reject(answer);
        var key = Fields.Key(Fields.Text(data, "idempotencyKey", 128));
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(answer)));
        var saved = db.ExternalDecision(id, key, checkpoint, digest);
        if (saved != null) return Receipt(saved);
        var target = db.ExternalInputTarget(id, Revision);
        using var status = new HttpRequestMessage(HttpMethod.Get, contract.Status.Replace("{id}", target));
        using var current = await JsonAsync(status, ctx.RequestAborted);
        var state = Fields.Text(current.RootElement, contract.StateField, 128);
        if (state == contract.HumanOnlyState) throw new ApiError(403, "external_human_required");
        if (state != contract.InputState || Fields.Text(current.RootElement, contract.CheckpointField, 128) != checkpoint)
            throw new ApiError(409, "stale_checkpoint");
        var (operation, existing) = db.ExternalDecisionIntent(id, key, checkpoint, digest);
        if (existing != null) return Receipt(existing);
        using var request = new HttpRequestMessage(HttpMethod.Post, contract.Respond.Replace("{id}", target))
        {
            Content = new StringContent(JsonSerializer.Serialize(new { checkpoint, response = answer }), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("If-Match", "\"" + checkpoint + "\"");
        request.Headers.Add("Idempotency-Key", operation);
        return await SubmitDecision(db, id, key, request);
    }

    public async Task<IResult> Cancel(HttpContext ctx, RunStore db, string id)
    {
        if (ctx.Items["operator"] is not true) throw new ApiError(403, "operator_required");
        if (contract.Cancel == null) throw new ApiError(403, "remote_cancel_disabled");
        using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
        Fields.Object(doc.RootElement, "idempotencyKey");
        var key = Fields.Key(Fields.Text(doc.RootElement, "idempotencyKey", 128));
        // This reserved operation cannot collide with any validated checkpoint identifier.
        const string cancel = "!cancel";
        var saved = db.ExternalDecision(id, key, cancel, cancel);
        if (saved != null) return Receipt(saved);
        var target = db.ExternalInputTarget(id, Revision);
        var (operation, existing) = db.ExternalDecisionIntent(id, key, cancel, cancel);
        if (existing != null) return Receipt(existing);
        using var request = new HttpRequestMessage(HttpMethod.Post, contract.Cancel.Replace("{id}", target));
        request.Headers.Add("Idempotency-Key", operation);
        return await SubmitDecision(db, id, key, request);
    }

    private async Task<IResult> SubmitDecision(RunStore db, string id, string key, HttpRequestMessage request)
    {
        try
        {
            // Once intent is durable a disconnected caller does not cancel the bounded upstream write.
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead);
            var outcome = response.IsSuccessStatusCode ? "accepted" :
                response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict ? "stale" : "uncertain";
            db.ExternalDecisionOutcome(id, key, outcome);
            return Receipt(outcome);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            db.ExternalDecisionOutcome(id, key, "uncertain");
            return Receipt("uncertain");
        }
    }

    private static IResult Receipt(string outcome) => outcome switch
    {
        "accepted" => Results.Accepted(value: new { outcome }),
        "stale" => throw new ApiError(409, "stale_checkpoint"),
        _ => throw new ApiError(409, "external_response_uncertain")
    };
}

public sealed partial class RunStore
{
    public string ExternalInputTarget(string run, string revision)
    {
        lock (sync) return Scalar("""
            SELECT remote FROM external JOIN runs ON runs.id=external.run WHERE run=$0 AND revision=$1 AND runs.state='suspended'
            """, run, revision) as string ?? throw new ApiError(409, "external_input_unavailable");
    }

    public string? ExternalDecision(string run, string key, string checkpoint, string digest)
    {
        lock (sync)
        {
            var existing = Rows("SELECT checkpoint,digest,outcome FROM external_decisions WHERE run=$0 AND key=$1",
                r => (Checkpoint: r.GetString(0), Digest: r.GetString(1), Outcome: r.GetString(2)), run, key).SingleOrDefault();
            if (existing.Outcome != null && (existing.Checkpoint != checkpoint || existing.Digest != digest))
                throw new ApiError(409, "idempotency_conflict");
            return existing.Outcome;
        }
    }

    public (string Operation, string? Existing) ExternalDecisionIntent(string run, string key, string checkpoint, string digest) =>
        Write<(string, string?)>(() =>
        {
            var existing = ExternalDecision(run, key, checkpoint, digest);
            if (existing != null) return ("", existing);
            var operation = Guid.NewGuid().ToString("N");
            if (Convert.ToInt64(Scalar("SELECT count(*) FROM external_decisions WHERE run=$0", run)) >= 16)
                throw new ApiError(429, "external_input_capacity");
            if (Exec("""
                INSERT OR IGNORE INTO external_decisions SELECT id,$1,$2,$3,$4,'pending' FROM runs WHERE id=$0 AND state='suspended'
                """, run, key, checkpoint, digest, operation) != 1)
                throw new ApiError(409, "checkpoint_claimed");
            Append(run, "external.response_intent", new { checkpoint, operation, actor = "local-operator" });
            return (operation, null);
        });

    public void ExternalDecisionOutcome(string run, string key, string outcome) => Write(() =>
    {
        Exec("UPDATE external_decisions SET outcome=$2 WHERE run=$0 AND key=$1", run, key, outcome);
        Exec("UPDATE external SET due=$1 WHERE run=$0", run, Now());
        Append(run, "external.response_" + outcome);
        return 0;
    });
}
