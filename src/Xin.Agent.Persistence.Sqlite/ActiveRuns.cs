namespace Xin.Agent.Service;

public sealed partial class RunStore
{
    public TimeSpan RemainingAge(Run run) => DateTimeOffset.Parse(run.CreatedAt).AddSeconds(Limits.RunAgeSeconds) - DateTimeOffset.UtcNow;

    public bool IsCancelling(string run)
    {
        lock (writer.Sync) return writer.Scalar("SELECT state FROM runs WHERE id=$0", run) as string == "cancelling";
    }

    public bool Ambiguous(string run) => HasExternalIntent(run) || HasOpenAttempt(run) || LocalUncertain(run);
}
