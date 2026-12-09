using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Xin.Agent.Service;

public sealed partial class RunStore
{
    public void RecordActivity(string run, string activity, string occurrence, string type, double? durationMs = null) => writer.Write(() =>
    {
        if (type == "activity.started" && Convert.ToInt64(writer.Scalar("SELECT count(*) FROM journal WHERE run=$0 AND type='activity.started'", run)) >= Limits.Activities)
            throw new InvalidOperationException("activity_limit");
        var count = writer.Exec("""
            INSERT INTO journal(run,seq,occurred,type,activity,occurrence)
            SELECT $0,COALESCE(MAX(seq),0)+1,$1,$2,$3,$4 FROM journal WHERE run=$0
            """, run, Now(), type, activity, occurrence);
        if (durationMs.HasValue) journal.Payload(run, new { durationMs });
        return count;
    });
}
