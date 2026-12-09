using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Xin.Agent.Service;

public sealed partial class RunStore
{
    public string Workspace(string run)
    {
        lock (writer.Sync) return (string)writer.Scalar("SELECT COALESCE(session,id) FROM runs WHERE id=$0", run)!;
    }

    public string BeginLocalCall(string run, string? toolName = null) => writer.Write(() =>
    {
        if ((string?)writer.Scalar("SELECT state FROM runs WHERE id=$0", run) != "running" ||
            Convert.ToInt64(writer.Scalar("SELECT count(*) FROM journal WHERE run=$0 AND type='tool.started'", run)) >= Limits.Tools)
            throw new InvalidOperationException("tool_limit");
        var call = Guid.NewGuid().ToString("N");
        writer.Exec("INSERT INTO local_calls VALUES($0,$1,0,0)", call, run);
        journal.Append(run, "tool.started", new { tool = toolName });
        return call;
    });

    public void LocalIntent(string run, string call) => writer.Write(() =>
    {
        if (writer.Exec("UPDATE local_calls SET intent=1 WHERE run=$0 AND id=$1 AND done=0 AND intent=0 AND (SELECT state FROM runs WHERE id=$0)='running'", run, call) != 1)
            throw new InvalidOperationException("local_operation_uncertain");
        journal.Append(run, "tool.intent");
        return 0;
    });

    public void EndLocalCall(string run, string call, bool completed) => writer.Write(() =>
    {
        if (completed) writer.Exec("UPDATE local_calls SET done=1 WHERE run=$0 AND id=$1", run, call);
        journal.Append(run, completed ? "tool.completed" : "tool.failed");
        return 0;
    });

    public bool LocalUncertain(string run)
    {
        lock (writer.Sync) return writer.Scalar("SELECT run FROM local_intents WHERE run=$0 AND done=0 UNION ALL SELECT run FROM local_calls WHERE run=$0 AND intent=1 AND done=0", run) != null;
    }
}
