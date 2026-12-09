namespace Xin.Agent.Service;

public sealed partial class RunStore
{
    public void Propose(string run, string callId) => Write(() =>
    {
        Exec("INSERT INTO proposed_calls VALUES($0,$1,NULL)", run, callId);
        Append(run, "tool.proposed");
        return 0;
    });

    public (string CallId, string Result) ToolPair(string run)
    {
        lock (sync) return Rows("SELECT call,result FROM proposed_calls WHERE run=$0 AND result IS NOT NULL",
            r => (r.GetString(0), r.GetString(1)), run).Single();
    }

    public void ExecuteProposed(string run) => Write(() =>
    {
        if (Scalar("SELECT call FROM proposed_calls WHERE run=$0 AND result IS NULL", run) == null)
            throw new InvalidOperationException("missing_proposed_call");
        var result = InvokeServiceName(run);
        return Exec("UPDATE proposed_calls SET result=$1 WHERE run=$0", run, result);
    });

    public string ServiceName(string run) => Write(() => InvokeServiceName(run));

    private string InvokeServiceName(string run)
    {
        if ((string?)Scalar("SELECT state FROM runs WHERE id=$0", run) != "running" ||
            Convert.ToInt64(Scalar("SELECT count(*) FROM journal WHERE run=$0 AND type='tool.started'", run)) >= Limits.Tools)
            throw new InvalidOperationException("tool_limit");
        Append(run, "tool.started");
        const string result = "xin-agent";
        Append(run, "tool.completed");
        return result;
    }
}
