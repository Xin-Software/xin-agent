using Xin.Agent.Core;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore
{
    public void WakeExternal(string id, string run, string digest) => writer.Write(() =>
    {
        if (writer.Scalar("SELECT digest FROM callbacks WHERE event=$0 UNION ALL SELECT digest FROM inbox WHERE event=$0", id) is string old)
        {
            if (digest != old) throw new ApiError(409, "event_conflict");
            return 0;
        }
        if (writer.Scalar("SELECT workflow FROM runs WHERE id=$0", run) as string != "delegate") throw new ApiError(404, "unknown_event_target");
        if (Convert.ToInt64(writer.Scalar("SELECT count(*) FROM callbacks WHERE run=$0", run)) >= 128) throw new ApiError(429, "callback_capacity");
        writer.Exec("INSERT INTO callbacks VALUES($0,$1,$2)", id, run, digest);
        writer.Exec("UPDATE external SET due=$1 WHERE run=$0", run, Now());
        journal.Append(run, "external.status_requested");
        return 0;
    });

    public void ReceiveEvent(string id, string run, string value, string digest) => writer.Write(() =>
    {
        if (writer.Scalar("SELECT digest FROM inbox WHERE event=$0 UNION ALL SELECT digest FROM callbacks WHERE event=$0", id) is string previous)
        {
            if (digest != previous) throw new ApiError(409, "event_conflict");
            return 0;
        }
        var state = writer.Scalar("SELECT state FROM runs WHERE id=$0 AND version='xin-wait-event-v2'", run) as string;
        if (state == null) throw new ApiError(404, "unknown_event_target");
        if (state is not ("queued" or "running" or "suspended") || writer.Scalar("SELECT event FROM inbox WHERE run=$0", run) != null)
            throw new ApiError(409, "event_target_closed");
        writer.Exec("INSERT INTO inbox VALUES($0,$1,$2,$3)", id, run, value, digest);
        journal.Append(run, "event.received");
        if (state == "suspended") Change(run, "resuming");
        return 0;
    });

    public bool HasEventReceipt(string run)
    {
        lock (writer.Sync) return writer.Scalar("SELECT event FROM inbox WHERE run=$0", run) != null;
    }

    public string EventValue(string run)
    {
        lock (writer.Sync) return writer.Scalar("SELECT value FROM inbox WHERE run=$0", run) as string
            ?? throw new InvalidOperationException("Missing event receipt");
    }
}
