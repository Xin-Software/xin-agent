using System.Collections.Concurrent;

namespace Xin.Agent.Core;

// In-process execution capability installed only by the native operation adapter.
// It admits governed work while Elsa is durably suspended; it grants no resources.
internal sealed class OperationScope : IDisposable
{
    private static readonly AsyncLocal<OperationScope?> current = new();
    private static readonly ConcurrentDictionary<(string Run, string Visit), OperationScope> active = new();
    private readonly OperationScope? prior;
    private readonly string run;
    private readonly string visit;
    private readonly CancellationToken token;
    private bool disposed;

    internal OperationScope(string run, string visit, CancellationToken token)
    {
        this.run = run; this.visit = visit; this.token = token;
        if (!active.TryAdd((run, visit), this)) throw new InvalidOperationException("Duplicate operation occurrence.");
        prior = current.Value;
        current.Value = this;
    }
    internal static bool Allows(string run) => current.Value is { disposed: false } scope && scope.run == run && !scope.token.IsCancellationRequested;
    internal static bool CanAdmit(string run, string? state) => current.Value is { disposed: false } scope
        ? scope.run == run && !scope.token.IsCancellationRequested && state is "running" or "resuming" or "suspended"
        : state == "running";
    internal static bool OtherActive(string run, string? visit) => visit != null && current.Value?.visit != visit &&
        active.TryGetValue((run, visit), out var scope) && !scope.disposed;
    public void Dispose()
    {
        disposed = true;
        active.TryRemove((run, visit), out _);
        current.Value = prior;
    }
}
