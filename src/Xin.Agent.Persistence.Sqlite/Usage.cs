using System.Text.Json;
using Xin.Agent.Core;
namespace Xin.Agent.Persistence.Sqlite;

internal sealed class SqliteAccounting(SqliteWriteContext writer, ExecutionLimits limits, Func<string, bool> policyCurrent, Catalog catalog, bool captureEvidence) : IResourceAccounting
{
    public ExecutionLimits Limits { get; } = limits;
    public void SetReason(string run, string reason) => writer.Write(() => writer.Exec("INSERT OR IGNORE INTO reasons VALUES($0,$1)", run, reason));

    public void RecordCompaction(string run, int omittedMessages, int beforeBytes, int afterBytes) => writer.Write(() =>
    {
        var occurrence = catalog.CurrentBlock.Value;
        if (occurrence?.Run == run)
            writer.Exec("""
                UPDATE activity_occurrences SET provenance=json_set(COALESCE(provenance,'{}'),'$.compaction',json($2))
                WHERE run=$0 AND visit=$1
                """, run, occurrence.Value.Visit, JsonSerializer.Serialize(new { omittedMessages, beforeBytes, afterBytes }));
        writer.Changed(run);
        return 0;
    });

    public void RecordModelResponse(string run, string attempt, IReadOnlyList<PromptPart> response) => writer.Write(() =>
    {
        if (writer.Scalar("SELECT 1 FROM attempts WHERE run=$0 AND id=$1", run, attempt) == null)
            throw new InvalidOperationException("unknown_attempt");
        CaptureModelEvidence(attempt, "response", response);
        writer.Changed(run);
        return 0;
    });

    private void CaptureModelEvidence(string attempt, string direction, IReadOnlyList<PromptPart>? parts)
    {
        var original = captureEvidence && parts != null ? JsonSerializer.SerializeToElement(parts, JsonSerializerOptions.Web) : (JsonElement?)null;
        var body = original is { } value ? JsonSerializer.Serialize(catalog.Secrets.Redact(value), JsonSerializerOptions.Web) : null;
        var availability = !captureEvidence ? "notCaptured" : body == null ? "unavailable"
            : System.Text.Encoding.UTF8.GetByteCount(body) > 65536 ? "truncated"
            : body == original!.Value.GetRawText() ? "available" : "redacted";
        if (availability == "truncated") body = null;
        writer.Exec("INSERT INTO model_evidence VALUES($0,$1,$2,$3) ON CONFLICT(attempt,direction) DO NOTHING", attempt, direction, availability, body);
    }

    internal void InitializeUsage() => writer.Write(() => writer.Exec("""
        CREATE TABLE IF NOT EXISTS usage_detail(attempt TEXT PRIMARY KEY,cached INTEGER,reasoning INTEGER);
        CREATE TABLE IF NOT EXISTS attempts(id TEXT PRIMARY KEY, run TEXT NOT NULL REFERENCES runs(id),
          input_cap INTEGER NOT NULL, output_cap INTEGER NOT NULL, input INTEGER, output INTEGER, state TEXT NOT NULL,block TEXT,visit TEXT,started TEXT NOT NULL,settled TEXT,
          provider TEXT,model TEXT,duration REAL,finish TEXT);
        CREATE TABLE IF NOT EXISTS model_evidence(attempt TEXT NOT NULL REFERENCES attempts(id),direction TEXT NOT NULL,availability TEXT NOT NULL,parts TEXT,PRIMARY KEY(attempt,direction));
        CREATE INDEX IF NOT EXISTS run_attempts ON attempts(run);
        """));

    public Usage GetUsage(string owner, string run, bool inclusive = true)
    {
        lock (writer.Sync)
        {
            if (writer.Scalar("SELECT 1 FROM runs WHERE id=$0 AND owner=$1", run, owner) == null) throw new ApiError(404, "unknown_run");
            return UsageForRun(run, inclusive);
        }
    }

    public bool HasAttempts(string run)
    {
        lock (writer.Sync) return UsageForRun(run).Calls > 0;
    }

    public bool HasOpenAttempt(string run)
    {
        lock (writer.Sync) return UsageForRun(run).Unsettled > 0;
    }

    internal Usage UsageForRun(string run, bool inclusive = false) => writer.Rows("""
        SELECT count(*),COALESCE(sum(input_cap),0),COALESCE(sum(output_cap),0),COALESCE(sum(input),0),
        COALESCE(sum(output),0),COALESCE(sum(CASE WHEN state<>'settled' THEN 1 ELSE 0 END),0), COALESCE(sum(cached),0),COALESCE(sum(reasoning),0) FROM attempts LEFT JOIN usage_detail ON usage_detail.attempt=attempts.id WHERE run=$0 OR ($1 AND run IN (SELECT child FROM run_tree WHERE ancestor=$0))
        """, r => new Usage(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7)), run, inclusive).Single();

    public string Reserve(string run, int inputCap, int outputCap, int? estimatedBytes = null, IReadOnlyList<PromptPart>? prompt = null) => writer.Write(() =>
    {
        var root = writer.Scalar("SELECT root FROM invocations WHERE child=$0", run) as string ?? run;
        if (!policyCurrent(run)) throw new InvalidOperationException("invocation_authority_changed");
        var used = UsageForRun(root, true);
        if (!OperationScope.CanAdmit(run, writer.Scalar("SELECT state FROM runs WHERE id=$0", run) as string) || inputCap < 1 || outputCap < 1)
            throw new InvalidOperationException("provider_budget_unavailable");
        var unsettled = writer.Rows("SELECT a.state,a.visit FROM attempts a WHERE a.run=$0 AND a.state<>'settled'",
            r => (State: r.GetString(0), Visit: r.IsDBNull(1) ? null : r.GetString(1)), run);
        if (unsettled.Any(a => a.State != "reserved" || !OperationScope.Allows(run) || !OperationScope.OtherActive(run, a.Visit)) || writer.Scalar("SELECT 1 FROM attempts WHERE state='uncertain' AND run IN (SELECT child FROM run_tree WHERE ancestor=$0)", root) != null) throw new InvalidOperationException("usage_uncertain");
        if (used.Calls >= Limits.Calls) throw new InvalidOperationException("provider_call_limit");
        var (chargedInput, chargedOutput) = (used.ReservedInput, used.ReservedOutput);
        if (Limits.ReuseSettledReservations)
        {
            (chargedInput, chargedOutput) = writer.Rows("""
                SELECT coalesce(sum(CASE WHEN state='settled' THEN input ELSE input_cap END),0),
                       coalesce(sum(CASE WHEN state='settled' THEN output ELSE output_cap END),0)
                FROM attempts WHERE run=$0 OR run IN (SELECT child FROM run_tree WHERE ancestor=$0)
                """, r => (r.GetInt64(0), r.GetInt64(1)), root).Single();
        }
        if (chargedInput + inputCap > Limits.CumulativeInput) throw new InvalidOperationException("input_budget_limit");
        if (chargedOutput + outputCap > Limits.CumulativeOutput) throw new InvalidOperationException("output_budget_limit");
        var id = Guid.NewGuid().ToString("N");
        var block = catalog.CurrentBlock.Value;
        var visit = block?.Run == run ? block?.Visit : null;
        var binding = writer.Scalar("SELECT binding FROM activity_occurrences WHERE visit=$0 AND run=$1", visit, run) as string;
        var configuration = binding == null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(binding);
        string? Setting(string key) => configuration is { } value && value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
        writer.Exec("INSERT INTO attempts VALUES($0,$1,$2,$3,NULL,NULL,'reserved',$4,$5,$6,NULL,$7,$8,NULL,NULL)", id, run, inputCap, outputCap,
            block?.Run == run ? block?.Block : null, visit, DateTimeOffset.UtcNow.ToString("O"), Setting("provider"), Setting("model"));
        CaptureModelEvidence(id, "request", prompt);
        writer.Changed(run);
        return id;
    });

    public bool Settle(string run, string attempt, long? input, long? output, long? cached = null, long? reasoning = null, double? elapsedMs = null, string? finish = null) => writer.Write(() =>
    {
        var prior = writer.Scalar("SELECT state FROM attempts WHERE run=$0 AND id=$1", run, attempt) as string
            ?? throw new InvalidOperationException("unknown_attempt");
        if (prior != "reserved")
        {
            var identical = writer.Scalar("""
                SELECT 1 FROM attempts a JOIN usage_detail d ON d.attempt=a.id WHERE a.id=$0
                AND a.input IS $1 AND a.output IS $2 AND d.cached IS $3 AND d.reasoning IS $4
                """, attempt, input, output, cached, reasoning);
            if (identical == null) throw new InvalidOperationException("settlement_conflict");
            return prior == "settled";
        }
        writer.Exec("INSERT INTO usage_detail VALUES($0,$1,$2)", attempt, cached, reasoning);
        var settled = writer.Exec("""
            UPDATE attempts SET input=$2,output=$3,state='settled' WHERE run=$0 AND id=$1 AND state='reserved'
            AND $2 BETWEEN 0 AND input_cap AND $3 BETWEEN 0 AND output_cap
            AND ($4 IS NULL OR $4 BETWEEN 0 AND $2) AND ($5 IS NULL OR $5 BETWEEN 0 AND $3)
            """, run, attempt, input, output, cached, reasoning) == 1;
        if (!settled)
            writer.Exec("UPDATE attempts SET state='uncertain',input=$2,output=$3 WHERE run=$0 AND id=$1 AND state='reserved'", run, attempt, input, output);
        writer.Exec("UPDATE attempts SET settled=$2,duration=$3,finish=$4 WHERE run=$0 AND id=$1", run, attempt,
            settled ? DateTimeOffset.UtcNow.ToString("O") : null, elapsedMs, finish == null ? null : catalog.Secrets.Redact(finish));
        writer.Changed(run);
        return settled;
    });
}

public sealed partial class RunStore
{
    public ModelValueEvidence ModelEvidence(string owner, string run, string attempt, string direction)
    {
        if (direction is not ("request" or "response")) throw new ApiError(422, "invalid_evidence_reference");
        lock (writer.Sync)
        {
            Get(owner, run);
            if (writer.Scalar("SELECT 1 FROM attempts WHERE run=$0 AND id=$1", run, attempt) == null)
                throw new ApiError(404, "unknown_model_invocation");
            return writer.Rows("SELECT availability,parts FROM model_evidence WHERE attempt=$0 AND direction=$1",
                r => new ModelValueEvidence(attempt, direction, r.GetString(0), r.IsDBNull(1) ? null : JsonSerializer.Deserialize<JsonElement>(r.GetString(1))),
                attempt, direction).SingleOrDefault() ?? new(attempt, direction, "unavailable", null);
        }
    }

    public bool HasAttempts(string run) => accounting.HasAttempts(run);
    public bool HasOpenAttempt(string run) => accounting.HasOpenAttempt(run);
    public Usage GetUsage(string owner, string run, bool inclusive = true) => accounting.GetUsage(owner, run, inclusive);
    public string Reserve(string run, int inputCap, int outputCap, int? estimatedBytes = null) =>
        accounting.Reserve(run, inputCap, outputCap, estimatedBytes);
    public bool Settle(string run, string attempt, long? input, long? output, long? cached = null, long? reasoning = null, double? elapsedMs = null, string? finish = null) =>
        accounting.Settle(run, attempt, input, output, cached, reasoning, elapsedMs, finish);
}
