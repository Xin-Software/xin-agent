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

    public bool OperationUncertain(string run, string visit)
    {
        lock (writer.Sync) return (HasExternalIntent(run) && !HasDelegatedResult(run)) ||
            writer.Scalar("SELECT 1 FROM local_intents WHERE run=$0 AND done=0", run) != null ||
            writer.Scalar("SELECT 1 FROM local_calls WHERE run=$0 AND (visit=$1 OR visit IS NULL) AND done=0 AND (intent=1 OR id IN (SELECT call FROM tool_approvals WHERE call IS NOT NULL))", run, visit) != null ||
            writer.Scalar("SELECT 1 FROM attempts a LEFT JOIN model_prompts p ON p.attempt=a.id WHERE a.run=$0 AND (p.visit=$1 OR p.visit IS NULL) AND a.state<>'settled'", run, visit) != null ||
            HasUnsettledChildren(run, visit);
    }

    public bool Ambiguous(string run)
    {
        lock (writer.Sync) return (HasExternalIntent(run) && !HasDelegatedResult(run)) || HasOpenAttempt(run) || LocalUncertain(run) ||
            writer.Scalar("SELECT 1 FROM run_tree JOIN runs ON id=child WHERE ancestor=$0 AND child!=$0 AND state IN ('uncertain','interrupted')", run) != null;
    }
}
