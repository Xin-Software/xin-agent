namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore
{
    // Only pre-invocation child instances used their original caller as the ledger run.
    public string ExecutionRunId(string instance)
    {
        lock (writer.Sync) return writer.Scalar("SELECT run FROM children WHERE child=$0", instance) as string ?? instance;
    }

}
