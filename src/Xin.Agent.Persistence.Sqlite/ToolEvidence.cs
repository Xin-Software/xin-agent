namespace Xin.Agent.Service;

public sealed partial class RunStore
{
    public void Propose(string run, string callId) => writer.Write(() =>
    {
        writer.Exec("INSERT INTO proposed_calls VALUES($0,$1,NULL)", run, callId);
        journal.Append(run, "tool.proposed");
        return 0;
    });

    public (string CallId, string Result) ToolPair(string run)
    {
        lock (writer.Sync) return writer.Rows("SELECT call,result FROM proposed_calls WHERE run=$0 AND result IS NOT NULL",
            r => (r.GetString(0), r.GetString(1)), run).Single();
    }

    public void ExecuteProposed(string run) => writer.Write(() =>
    {
        if (writer.Scalar("SELECT call FROM proposed_calls WHERE run=$0 AND result IS NULL", run) == null)
            throw new InvalidOperationException("missing_proposed_call");
        var result = InvokeServiceName(run);
        return writer.Exec("UPDATE proposed_calls SET result=$1 WHERE run=$0", run, result);
    });

    public string ServiceName(string run) => writer.Write(() => InvokeServiceName(run));

    private string InvokeServiceName(string run)
    {
        DemandResource(run, "tool", "service_name");
        if ((string?)writer.Scalar("SELECT state FROM runs WHERE id=$0", run) != "running" ||
            Convert.ToInt64(writer.Scalar("SELECT count(*) FROM journal WHERE run=$0 AND type='tool.started'", run)) >= Limits.Tools)
            throw new InvalidOperationException("tool_limit");
        journal.Append(run, "tool.started");
        const string result = "xin-agent";
        journal.Append(run, "tool.completed");
        return result;
    }
}
