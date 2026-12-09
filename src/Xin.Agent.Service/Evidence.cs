using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;

namespace Xin.Agent.Service;

public sealed record Evidence(long AsOfSequence, bool Incomplete, Usage Usage, long RemainingCalls, long ToolFailures);
public sealed record Annotation(long Sequence, string Actor, string Note);

public sealed partial class RunStore
{
    public Evidence Snapshot(string run)
    {
        lock (sync)
        {
            var usage = UsageForRun(run);
            var counters = Rows("""
                SELECT COALESCE(MAX(seq),0),COALESCE(sum(CASE WHEN type='tool.failed' THEN 1 ELSE 0 END),0)
                FROM journal WHERE run=$0
                """, r => (Seq: r.GetInt64(0), Failures: r.GetInt64(1)), run).Single();
            var state = Scalar("SELECT state FROM runs WHERE id=$0", run) as string;
            return new(counters.Seq, state != "completed", usage, Math.Max(0, Limits.Calls - usage.Calls), counters.Failures);
        }
    }

    public List<Annotation> Annotations(string owner, string run)
    {
        lock (sync)
        {
            Get(owner, run);
            return Rows("SELECT seq,actor,note FROM annotations WHERE run=$0 ORDER BY seq LIMIT 32",
                r => new Annotation(r.GetInt64(0), r.GetString(1), r.GetString(2)), run);
        }
    }

    public Annotation Annotate(string owner, string run, string note) => Write(() =>
    {
        ProtectedValues.Reject(note);
        var prior = Annotations(owner, run);
        if (prior.Count == 32) throw new ApiError(429, "annotation_capacity");
        Append(run, "execution.annotated");
        var sequence = Convert.ToInt64(Scalar("SELECT MAX(seq) FROM journal WHERE run=$0", run));
        Exec("INSERT INTO annotations VALUES($0,$1,$2,$3)", run, sequence, owner, note);
        return new Annotation(sequence, owner, note);
    });

    public object History(string owner, string workflow, int limit)
    {
        Catalog.Version(workflow);
        if (limit is < 1 or > 32) throw new ApiError(422, "history_limit");
        lock (sync)
            return Rows("SELECT id,state FROM runs WHERE owner=$0 AND workflow=$1 ORDER BY created DESC LIMIT $2",
                r => new { runId = r.GetString(0), state = r.GetString(1) }, owner, workflow, limit);
    }
}

[Activity("Xin")]
public sealed class BudgetAvailable : CodeActivity<bool>
{
    protected override void Execute(ActivityExecutionContext context)
    {
        var snapshot = context.GetRequiredService<RunStore>().Snapshot(context.RootRun());
        context.SetResult(snapshot.RemainingCalls > 0 && snapshot.Usage.Unsettled == 0);
    }
}

[Activity("Xin")]
public sealed class ReadEvidence : CodeActivity
{
    protected override void Execute(ActivityExecutionContext context)
    {
        var current = context.GetRequiredService<RunStore>().Snapshot(context.RootRun());
        context.WorkflowExecutionContext.Output["result"] = JsonSerializer.Serialize(current, JsonSerializerOptions.Web);
    }
}
