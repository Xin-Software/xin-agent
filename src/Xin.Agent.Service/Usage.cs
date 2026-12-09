namespace Xin.Agent.Service;

public sealed record Usage(long Calls, long ReservedInput, long ReservedOutput, long ReportedInput, long ReportedOutput, long Unsettled, long ReportedCachedInput, long ReportedReasoning);

public sealed partial class RunStore
{
    public void InitializeUsage() => Write(() => Exec("""
        CREATE TABLE IF NOT EXISTS usage_detail(attempt TEXT PRIMARY KEY,cached INTEGER,reasoning INTEGER);
        CREATE TABLE IF NOT EXISTS attempts(id TEXT PRIMARY KEY, run TEXT NOT NULL REFERENCES runs(id),
          input_cap INTEGER NOT NULL, output_cap INTEGER NOT NULL, input INTEGER, output INTEGER, state TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS run_attempts ON attempts(run);
        """));

    public Usage GetUsage(string owner, string run)
    {
        lock (sync)
        {
            Get(owner, run);
            return UsageForRun(run);
        }
    }

    public bool HasAttempts(string run)
    {
        lock (sync) return UsageForRun(run).Calls > 0;
    }

    public bool HasOpenAttempt(string run)
    {
        lock (sync) return UsageForRun(run).Unsettled > 0;
    }

    private Usage UsageForRun(string run) => Rows("""
        SELECT count(*),COALESCE(sum(input_cap),0),COALESCE(sum(output_cap),0),COALESCE(sum(input),0),
        COALESCE(sum(output),0),COALESCE(sum(CASE WHEN state<>'settled' THEN 1 ELSE 0 END),0), COALESCE(sum(cached),0),COALESCE(sum(reasoning),0) FROM attempts LEFT JOIN usage_detail ON usage_detail.attempt=attempts.id WHERE run=$0
        """, r => new Usage(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7)), run).Single();

    public string Reserve(string run, int inputCap, int outputCap, int? estimatedBytes = null) => Write(() =>
    {
        var used = UsageForRun(run);
        if (Scalar("SELECT interaction FROM live_grants WHERE run=$0 AND consumed=0", run) != null ||
            (string?)Scalar("SELECT state FROM runs WHERE id=$0", run) != "running" || inputCap < 1 || outputCap < 1)
            throw new InvalidOperationException("provider_budget_unavailable");
        if (used.Unsettled > 0) throw new InvalidOperationException("usage_uncertain");
        if (used.Calls >= Limits.Calls) throw new InvalidOperationException("provider_call_limit");
        if (used.ReservedInput + inputCap > Limits.CumulativeInput) throw new InvalidOperationException("input_budget_limit");
        if (used.ReservedOutput + outputCap > Limits.CumulativeOutput) throw new InvalidOperationException("output_budget_limit");
        var id = Guid.NewGuid().ToString("N");
        Exec("INSERT INTO attempts VALUES($0,$1,$2,$3,NULL,NULL,'reserved')", id, run, inputCap, outputCap);
        Append(run, "inference.started", new { attemptId = id, inputCap, outputCap, estimatedBytes });
        return id;
    });

    public bool Settle(string run, string attempt, long? input, long? output, long? cached = null, long? reasoning = null, double? elapsedMs = null, string? finish = null) => Write(() =>
    {
        Exec("INSERT INTO usage_detail VALUES($0,$1,$2)", attempt, cached, reasoning);
        var settled = Exec("""
            UPDATE attempts SET input=$2,output=$3,state='settled' WHERE run=$0 AND id=$1 AND state='reserved'
            AND $2 BETWEEN 0 AND input_cap AND $3 BETWEEN 0 AND output_cap
            AND ($4 IS NULL OR $4 BETWEEN 0 AND $2) AND ($5 IS NULL OR $5 BETWEEN 0 AND $3)
            """, run, attempt, input, output, cached, reasoning) == 1;
        if (!settled)
            Exec("UPDATE attempts SET state='uncertain',input=$2,output=$3 WHERE run=$0 AND id=$1 AND state='reserved'", run, attempt, input, output);
        Append(run, settled ? "inference.completed" : "inference.uncertain", new { attemptId = attempt, input, output, cached, reasoning, elapsedMs, finish });
        return settled;
    });
}
