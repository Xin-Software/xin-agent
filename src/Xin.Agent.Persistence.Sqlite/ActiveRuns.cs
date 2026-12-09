using Xin.Agent.Core;
namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore
{
    public TimeSpan RemainingAge(Run run)
    {
        lock (writer.Sync)
        {
            var created = writer.Scalar("SELECT created FROM runs JOIN invocations ON root=id WHERE child=$0", run.RunId) as string ?? run.CreatedAt;
            return DateTimeOffset.Parse(created).AddSeconds(Limits.RunAgeSeconds) - DateTimeOffset.UtcNow;
        }
    }

    public bool IsCancelling(string run)
    {
        lock (writer.Sync) return writer.Scalar("SELECT state FROM runs WHERE id=$0", run) as string == "cancelling";
    }

    public bool Ambiguous(string run)
    {
        lock (writer.Sync) return writer.Scalar("SELECT 1 FROM reasons WHERE run=$0 AND reason='legacy_child_reconciliation_required'", run) != null || HasExternalIntent(run) || HasOpenAttempt(run) || LocalUncertain(run) ||
            writer.Scalar("SELECT 1 FROM run_tree JOIN runs ON id=child WHERE ancestor=$0 AND child!=$0 AND state IN ('uncertain','interrupted')", run) != null;
    }
}
