
namespace Xin.Agent.Service;

public sealed partial class RunStore
{
    public string RootOf(string instance)
    {
        lock (writer.Sync) return writer.Scalar("SELECT run FROM children WHERE child=$0", instance) as string ?? instance;
    }

    public string Child(string run, string occurrence, string version) => writer.Write(() =>
    {
        if (writer.Scalar("SELECT child FROM children WHERE run=$0 AND occurrence=$1 AND version=$2", run, occurrence, version) is string prior) return prior;
        if (Convert.ToInt64(writer.Scalar("SELECT count(*) FROM children WHERE run=$0", run)) >= 4) throw new InvalidOperationException("subworkflow_limit");
        var child = Guid.NewGuid().ToString("N");
        writer.Exec("INSERT INTO children VALUES($0,$1,$2,$3)", child, run, occurrence, version);
        journal.Append(run, "subworkflow.started", new { child, version, occurrence });
        return child;
    });
}
