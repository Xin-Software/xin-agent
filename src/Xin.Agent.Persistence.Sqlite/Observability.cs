using Xin.Agent.Core;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore
{
    public void RecordActivity(string run, string activity, string occurrence, string type, double? durationMs = null, string? ownerOccurrence = null, string? ownerActivity = null, string? phase = null, bool authored = true) => writer.Write(() =>
    {
        if (type == "activity.started" && TreeActivityCharges(run) >= Limits.Activities)
            throw new InvalidOperationException("activity_limit");
        if (type == "activity.started")
            writer.Exec("INSERT INTO activity_charges VALUES($0,1) ON CONFLICT(run) DO UPDATE SET activations=activations+1", run);
        var status = type switch
        {
            "activity.started" => "running",
            "activity.failed" => "faulted",
            "activity.cancelled" => "cancelled",
            "activity.waiting" => "suspended",
            _ => "completed"
        };
        var now = Now();
        if (authored && ownerOccurrence == null)
        {
            writer.Exec("""
                INSERT INTO activity_occurrences(run,visit,block,number,started,updated,status,completed,duration,activations)
                SELECT $0,$1,$2,COUNT(*)+1,$3,$3,$4,$5,$6,$7 FROM activity_occurrences WHERE run=$0 AND block=$2
                ON CONFLICT(visit) DO UPDATE SET status=excluded.status,updated=excluded.updated,
                    completed=excluded.completed,duration=activity_occurrences.duration+excluded.duration,
                    activations=activity_occurrences.activations+excluded.activations
                """, run, occurrence, activity, now, status, status is "running" or "suspended" ? null : now,
                durationMs ?? 0, type == "activity.started" ? 1 : 0);
        }
        else if (ownerOccurrence != null && ownerActivity != null && phase is "dispatch" or "background" or "delivery")
        {
            writer.Exec("""
                UPDATE activity_occurrences SET updated=$2,phases=json_set(phases,$3,json($4))
                WHERE run=$0 AND visit=$1
                """, run, ownerOccurrence, now, "$." + phase,
                System.Text.Json.JsonSerializer.Serialize(new { status, observedAt = now, durationMs }));
        }
        var count = writer.Exec("""
            INSERT INTO journal(run,seq,occurred,type,activity,occurrence)
            SELECT $0,COALESCE(MAX(seq),0)+1,$1,$2,$3,$4 FROM journal WHERE run=$0
            """, run, Now(), type, activity, occurrence);
        if (durationMs.HasValue) journal.Payload(run, new { durationMs });
        return count;
    });
}
