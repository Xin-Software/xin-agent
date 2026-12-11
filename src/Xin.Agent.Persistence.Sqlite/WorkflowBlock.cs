using Xin.Agent.Core;
using System.Globalization;
using System.Text.Json;

namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore
{
    public void CancelVisit(string run, string visit) => writer.Write(() =>
    {
        if (writer.Exec("UPDATE block_questions SET state='cancelled' WHERE run=$0 AND id=$1 AND state IN ('staged','pending')", run, visit) > 0)
            journal.Append(run, "interaction.cancelled", new { interactionId = visit });
        foreach (var child in writer.Rows("SELECT child,state FROM invocations JOIN runs ON id=child WHERE parent=$0 AND visit=$1 AND state IN ('queued','running','resuming','suspended')",
            r => (Id: r.GetString(0), State: r.GetString(1)), run, visit))
        {
            CloseInteraction(child.Id, "cancelled");
            Change(child.Id, child.State == "queued" ? "cancelled" : "cancelling");
            writer.AfterCommit(() => Active.Signal(child.Id));
        }
        // The cancelled parent activity must not consume a late result. Descendant settlement
        // remains independently tracked by HasUnsettledChildren, including uncertain effects.
        writer.Exec("UPDATE invocations SET consumed=1 WHERE parent=$0 AND visit=$1", run, visit);
        return 0;
    });

    public string BlockVersion(string run)
    {
        lock (writer.Sync)
            return (string)writer.Scalar("SELECT version FROM runs WHERE id=$0", run)!;
    }

    public void SetReply(string run, string visit, string? outcome = null) =>
        writer.Write(() =>
        {
            var inserted = writer.Exec("INSERT OR IGNORE INTO block_values VALUES($0,'reply.visit',$1)", run, visit);
            var priorVisit = writer.Scalar("SELECT value FROM block_values WHERE run=$0 AND name='reply.visit'", run) as string;
            var priorOutcome = writer.Scalar("SELECT value FROM block_values WHERE run=$0 AND name='reply.outcome'", run) as string;
            if (priorVisit != visit) throw new InvalidDataException("competing_replies");
            if (inserted == 0 && priorOutcome != outcome) throw new InvalidDataException("terminal_outcome_conflict");
            if (outcome != null) writer.Exec("INSERT OR IGNORE INTO block_values VALUES($0,'reply.outcome',$1)", run, outcome);
            return 0;
        });

    public string AssignSessionVariable(string run, string visit, string name, string value, bool add) => writer.Write(() =>
    {
        if (writer.Scalar("SELECT output FROM block_visits WHERE run=$0 AND visit=$1", run, visit) is string prior)
            return prior;
        var key = "vars.session." + name;
        if (add)
        {
            var current = writer.Scalar("SELECT value FROM block_values WHERE run=$0 AND name=$1", run, key) as string ?? "0";
            value = (decimal.Parse(current, CultureInfo.InvariantCulture) + decimal.Parse(value, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture);
        }
        value = Catalog.Secrets.Redact(value);
        writer.Exec("INSERT OR REPLACE INTO block_values VALUES($0,$1,$2)", run, key, value);
        writer.Exec("UPDATE block_visits SET output=$2 WHERE run=$0 AND visit=$1", run, visit, value);
        return value;
    });

    public string AssignTypedVariable(string run, string visit, WorkflowVariable variable, JsonElement operand, bool add) => writer.Write(() =>
    {
        if (writer.Scalar("SELECT output FROM block_visits WHERE run=$0 AND visit=$1", run, visit) is string prior) return prior;
        var schema = ValueSchema.Compile(variable.Schema);
        if (add)
        {
            var current = writer.Scalar("SELECT value FROM block_values WHERE run=$0 AND name=$1", run, variable.Key) as string
                ?? throw new InvalidDataException("Uninitialised arithmetic operand.");
            var left = JsonSerializer.Deserialize<JsonElement>(current);
            schema.Validate(left, variable.Key);
            operand = TypedWorkflow.Add(left, operand, schema.Type);
        }
        schema.Validate(operand, variable.Key);
        var output = operand.GetRawText();
        Catalog.Secrets.Reject(output);
        writer.Exec("INSERT OR REPLACE INTO block_values VALUES($0,$1,$2)", run, variable.Key, output);
        writer.Exec("UPDATE block_visits SET output=$2 WHERE run=$0 AND visit=$1", run, visit, output);
        return output;
    });

    public void PutBlockValue(string run, string key, string value) =>
        writer.Write(() =>
            writer.Exec(
                "INSERT OR REPLACE INTO block_values VALUES($0,$1,$2)",
                run,
                key,
                Catalog.Secrets.Redact(value)
            )
        );

    public string? BlockValue(string run, string name)
    {
        lock (writer.Sync) return writer.Scalar("SELECT value FROM block_values WHERE run=$0 AND name=$1", run, name) as string;
    }

    public Dictionary<string, string> BlockValues(string run)
    {
        lock (writer.Sync)
            return writer.Rows(
                    "SELECT name,value FROM block_values WHERE run=$0",
                    r => (r.GetString(0), r.GetString(1)),
                    run
                )
                .ToDictionary();
    }

    public void BlockEvent(string run, string block, string visit, string type, object data) =>
        writer.Write(() =>
        {
            writer.Exec(
                "INSERT INTO journal(run,seq,occurred,type,activity,occurrence) SELECT $0,COALESCE(MAX(seq),0)+1,$1,$2,$3,$4 FROM journal WHERE run=$0",
                run,
                Now(),
                type,
                block,
                visit
            );
            journal.Payload(run, data);
            return 0;
        });

    public void StageQuestion(
        string run,
        string visit,
        string block,
        string kind,
        string title,
        string description,
        string[] choices
    ) =>
        writer.Write(() =>
            writer.Exec(
                "INSERT OR IGNORE INTO block_questions VALUES($0,$1,$2,$3,$4,$5,$6,'staged',NULL,NULL,NULL,$7,$8)",
                visit,
                run,
                block,
                kind == "Text input" ? "text"
                    : kind == "Confirmation" ? "confirm"
                    : "choice",
                title,
                description,
                JsonSerializer.Serialize(choices),
                Now(),
                DateTimeOffset.UtcNow.AddHours(1).ToString("O")
            )
        );

    public string QuestionAnswer(string visit)
    {
        lock (writer.Sync)
            return writer.Scalar(
                    "SELECT answer FROM block_questions WHERE id=$0 AND state='resolved'",
                    visit
                ) as string
                ?? throw new InvalidDataException("pending_answer");
    }

    public string? ResolvedVisit(string run, IEnumerable<string> visits)
    {
        lock (writer.Sync)
            return visits.FirstOrDefault(v => Ready(run, v) ||
                writer.Scalar(
                    "SELECT id FROM block_questions WHERE id=$0 AND run=$1 AND state='resolved'",
                    v,
                    run
                ) != null
            );
    }

    public bool HaveQuestions(string run, IEnumerable<string> visits)
    {
        lock (writer.Sync)
            return visits.All(v => Waiting(run, v) ||
                writer.Scalar("""
                    SELECT id FROM block_questions WHERE run=$0 AND id=$1
                    AND NOT EXISTS (SELECT 1 FROM tool_approvals WHERE visit=$1 AND call IS NOT NULL)
                    """, run, v) != null
            );
    }

    public void WaitQuestions(Run run, IEnumerable<string> visits) =>
        writer.Write(() =>
        {
            if (IsCancelling(run.RunId))
                return 0;
            // A native completion may commit after this dispatcher's state read.
            // Preserve its durable wakeup; the next dispatch reconciles the fresh checkpoint.
            if (run.State == "running" && writer.Scalar("SELECT state FROM runs WHERE id=$0", run.RunId) is string current && current == "resuming")
                return 0;
            ArmCalls(run.RunId, visits);
            foreach (var v in visits)
                if (
                    writer.Exec(
                        "UPDATE block_questions SET state='pending' WHERE id=$0 AND run=$1 AND state='staged'",
                        v,
                        run.RunId
                    ) > 0
                )
                    journal.Append(run.RunId, "interaction.requested", new { interactionId = v });
            Change(run.RunId, ResolvedVisit(run.RunId, visits) == null ? "suspended" : "resuming");
            return 0;
        });

    private List<Decision> Questions(string? owner, string? id, string? run) =>
        writer.Rows(
            """
            SELECT q.id,q.run,q.kind,q.title,q.description,q.options,q.state,q.answer,q.created,q.expires,q.block,r.version FROM block_questions q
            JOIN runs r ON r.id=q.run WHERE q.state!='staged' AND ($0 IS NULL OR r.owner=$0) AND ($1 IS NULL OR q.id=$1)
            AND ($2 IS NULL OR q.run IN (SELECT child FROM run_tree WHERE ancestor=$2)) ORDER BY (q.state='pending') DESC,q.rowid LIMIT 256
            """,
            r => new Decision(
                r.GetString(0),
                r.GetString(1),
                r.GetString(6) == "pending" ? 1 : 2,
                r.GetString(6),
                r.IsDBNull(7) ? null : r.GetString(7),
                r.GetString(9),
                r.GetString(2),
                r.GetString(4),
                r.GetString(8)
            )
            {
                ResponseSchema = r.GetString(2) == "text" ? Catalog.DesignFor(r.GetString(11))?.Rows.SingleOrDefault(x => x.Id == r.GetString(10))?.ResponseSchema : null,
                OptionDescriptors = r.GetString(2) == "choice" && Catalog.UsesTypedData(r.GetString(11))
                    ? Catalog.DesignFor(r.GetString(11))?.Rows.SingleOrDefault(x => x.Id == r.GetString(10))?.Routes
                        .Where(e => e.Id is not ("failed" or "operational")).Select(e => new DecisionOption(e.Id, e.Label)).ToArray() : null,
                Question = r.GetString(3),
                Choices = JsonSerializer.Deserialize<string[]>(r.GetString(5)),
            },
            owner,
            id,
            run
        );
}
