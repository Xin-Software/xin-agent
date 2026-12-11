namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore
{
    public string ServiceName(string run) => writer.Write(() => InvokeServiceName(run));

    private string InvokeServiceName(string run)
    {
        DemandResource(run, "tool", "service_name");
        if (!OperationAdmitted(run) ||
            TreeEvents(run, "tool.started") >= Limits.Tools)
            throw new InvalidOperationException("tool_limit");
        journal.Append(run, "tool.started");
        const string result = "xin-agent";
        journal.Append(run, "tool.completed");
        return result;
    }
}
