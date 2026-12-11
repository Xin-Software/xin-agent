using Xin.Agent.Core;
using System.Text.Json;

namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore
{
    public Evidence Snapshot(string run)
    {
        lock (writer.Sync)
        {
            var usage = accounting.UsageForRun(run, true);
            var rootUsage = IsChild(run) ? accounting.UsageForRun(TraceParent(run).Root, true) : usage;
            var revision = Convert.ToInt64(writer.Scalar("SELECT record_revision FROM runs WHERE id=$0", run));
            var failures = Convert.ToInt64(writer.Scalar("SELECT count(*) FROM local_calls WHERE run=$0 AND status='failed'", run));
            var state = writer.Scalar("SELECT state FROM runs WHERE id=$0", run) as string;
            return new(revision, state != "completed", usage, Math.Max(0, Limits.Calls - rootUsage.Calls), failures);
        }
    }

    public List<Annotation> Annotations(string owner, string run)
    {
        lock (writer.Sync)
        {
            Get(owner, run);
            return writer.Rows("SELECT seq,actor,note FROM annotations WHERE run=$0 ORDER BY seq LIMIT 32",
                r => new Annotation(r.GetInt64(0), r.GetString(1), r.GetString(2)), run);
        }
    }

    public Annotation Annotate(string owner, string run, string note) => writer.Write(() =>
    {
        Catalog.Secrets.Reject(note);
        var prior = Annotations(owner, run);
        if (prior.Count == 32) throw new ApiError(429, "annotation_capacity");
        writer.Changed(run);
        var sequence = Convert.ToInt64(writer.Scalar("SELECT COALESCE(MAX(seq),0)+1 FROM annotations WHERE run=$0", run));
        writer.Exec("INSERT INTO annotations VALUES($0,$1,$2,$3)", run, sequence, owner, note);
        return new Annotation(sequence, owner, note);
    });

    public object History(string owner, string workflow, int limit)
    {
        Catalog.Version(workflow);
        if (limit is < 1 or > 32) throw new ApiError(422, "history_limit");
        lock (writer.Sync)
            return writer.Rows("SELECT id,state FROM runs WHERE owner=$0 AND workflow=$1 ORDER BY created DESC LIMIT $2",
                r => new { runId = r.GetString(0), state = r.GetString(1) }, owner, workflow, limit);
    }
}
