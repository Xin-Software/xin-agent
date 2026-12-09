using System.Collections.Concurrent;

namespace Xin.Agent.Service;

internal sealed class ActiveRuns : IDisposable
{
    private static readonly ConcurrentDictionary<string, ActiveRuns> registrations = new();
    private readonly CancellationTokenSource source;
    private readonly string id;
    public CancellationToken Token => source.Token;
    public ActiveRuns(string run, CancellationToken host, TimeSpan? remaining)
    {
        source = CancellationTokenSource.CreateLinkedTokenSource(host);
        if (remaining.HasValue) source.CancelAfter(remaining.Value > TimeSpan.Zero ? remaining.Value : TimeSpan.Zero);
        id = run;
        if (!registrations.TryAdd(run, this)) throw new InvalidOperationException("Duplicate active run");
    }

    public static void Signal(string run)
    {
        if (registrations.TryGetValue(run, out var active))
            try { active.source.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        registrations.TryRemove(id, out _);
        source.Dispose();
    }
}

public sealed partial class RunStore
{
    public TimeSpan RemainingAge(Run run) => DateTimeOffset.Parse(run.CreatedAt).AddSeconds(Limits.RunAgeSeconds) - DateTimeOffset.UtcNow;

    public bool IsCancelling(string run)
    {
        lock (sync) return Scalar("SELECT state FROM runs WHERE id=$0", run) as string == "cancelling";
    }

    public bool Ambiguous(string run) => HasExternalIntent(run) || HasOpenAttempt(run) || LocalUncertain(run);
}
