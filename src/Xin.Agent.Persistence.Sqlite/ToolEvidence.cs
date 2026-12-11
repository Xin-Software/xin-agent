namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore
{
    public string ServiceName(string run) => writer.Write(() => InvokeServiceName(run));

    private string InvokeServiceName(string run)
    {
        DemandResource(run, "tool", "service_name");
        var call = AdmitLocalCall(run, "service_name");
        writer.Exec("UPDATE local_calls SET done=1,status='completed',settled=$1 WHERE id=$0", call, Now());
        const string result = "xin-agent";
        journal.Append(run, "tool.completed");
        return result;
    }
}
