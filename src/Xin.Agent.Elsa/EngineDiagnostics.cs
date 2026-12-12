using Elsa.Workflows;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;

namespace Xin.Agent.Workflows;

// Suppress only optional history sinks. DefaultCommitStateHandler still persists bookmarks,
// variables and workflow state and clears the native per-turn diagnostic buffers itself.
public sealed class DisabledEngineDiagnostics : ILogRecordSink<ActivityExecutionRecord>, ILogRecordSink<WorkflowExecutionLogRecord>
{
    public Task PersistExecutionLogsAsync(WorkflowExecutionContext context, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
