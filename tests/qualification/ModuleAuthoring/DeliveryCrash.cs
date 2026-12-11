using System.Diagnostics;
using Elsa.Features.Services;
using Xin.Agent.Core;
using Xin.Agent.Persistence.Sqlite;
using Xin.Agent.Workflows;

namespace Qualification;

// Kill the qualification host after the real SQLite transaction commits and before
// returning to the Elsa resume callback. No production activity or runtime hook is needed.
internal sealed class DeliveryCrash : IXinModule
{
    public void Configure(IServiceCollection services, Catalog catalog, string stateDirectory, IConfiguration config) =>
        services.AddSingleton<IWorkflowInvocations>(sp => new CrashAfterConsume(sp.GetRequiredService<RunStore>()));

    public void RegisterActivities(IModule elsa) { }

    private sealed class CrashAfterConsume(RunStore store) : IWorkflowInvocations
    {
        public bool HasUnsettledChildren(string parent) => store.HasUnsettledChildren(parent);
        public bool HasUnsettledChildren(string parent, string visit) => store.HasUnsettledChildren(parent, visit);
        public bool HasCalls(string parent) => store.HasCalls(parent);
        public bool IsChild(string run) => store.IsChild(run);
        public IReadOnlyList<Invocation> BeginCalls(string parent, string visit, string bookmark, IReadOnlyList<WorkflowCall> calls, bool tools = false) =>
            store.BeginCalls(parent, visit, bookmark, calls, tools);
        public IReadOnlyList<Invocation> Consume(string parent, string visit)
        {
            var receipts = store.Consume(parent, visit);
            Process.GetCurrentProcess().Kill();
            Thread.Sleep(Timeout.Infinite);
            return receipts;
        }
        public bool Waiting(string parent, string visit) => store.Waiting(parent, visit);
        public bool MatchesBookmark(string parent, string visit, string bookmark) => store.MatchesBookmark(parent, visit, bookmark);
        public bool Ready(string parent, string visit) => store.Ready(parent, visit);
    }
}
