using System.Collections.Concurrent;

namespace Xin.Agent.Service;

public sealed class ActiveRunRegistry
{
    private readonly ConcurrentDictionary<string, Lease> registrations = new();
    internal Lease Register(string run, CancellationToken host, TimeSpan? remaining) => new(this, run, host, remaining);

    internal void Signal(string run)
    {
        if (registrations.TryGetValue(run, out var active)) active.Cancel();
    }

    internal sealed class Lease : IDisposable
    {
        private readonly ActiveRunRegistry registry;
        private readonly CancellationTokenSource source;
        private readonly string id;
        public CancellationToken Token => source.Token;
        public Lease(ActiveRunRegistry registry, string run, CancellationToken host, TimeSpan? remaining)
        {
            source = CancellationTokenSource.CreateLinkedTokenSource(host);
            if (remaining.HasValue) source.CancelAfter(remaining.Value > TimeSpan.Zero ? remaining.Value : TimeSpan.Zero);
            this.registry = registry;
            id = run;
            if (!registry.registrations.TryAdd(run, this)) throw new InvalidOperationException("Duplicate active run");
        }

        internal void Cancel()
        {
            try { source.Cancel(); } catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            registry.registrations.TryRemove(id, out _);
            source.Dispose();
        }
    }
}

