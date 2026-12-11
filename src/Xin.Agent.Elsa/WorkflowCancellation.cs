using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Xin.Agent.Core;

namespace Xin.Agent.Workflows;

// Durable capabilities are addresses in the pinned graph, not JSON values supplied by tools.
// Elsa owns context cancellation, scheduled work withdrawal and bookmark removal.
internal static class WorkflowCancellation
{
    private const string Signals = "Xin:CancellationSignals";
    internal const string SettlementBookmark = "Xin.Settlement";

    private static HashSet<string> Read(ActivityExecutionContext context) =>
        JsonSerializer.Deserialize<HashSet<string>>(context.WorkflowExecutionContext.GetProperty<string>(Signals) ?? "[]")!;

    internal static bool Requested(ActivityExecutionContext context, WorkflowRow row) =>
        row.CancellationSources?.Any(Read(context).Contains) == true;

    internal static async ValueTask Cancel(ActivityExecutionContext context)
    {
        foreach (var child in context.Children.ToArray()) await Cancel(child);
        context.GetRequiredService<IBlockState>().CancelVisit(context.ExecutionRunId(), context.Id);
        await context.CancelActivityAsync();
    }

    internal static async ValueTask Signal(ActivityExecutionContext context, WorkflowDesign graph, WorkflowRow source)
    {
        var signals = Read(context);
        var first = signals.Add(source.Id);
        context.WorkflowExecutionContext.SetProperty(Signals, JsonSerializer.Serialize(signals));
        if (first) context.GetRequiredService<IBlockState>().BlockEvent(context.ExecutionRunId(), source.Id, context.Id,
            "cancellation.requested", new { source = source.Id });
        var subscribers = graph.Rows.Where(row => row.CancellationSources?.Contains(source.Id) == true).Select(row => row.Id).ToHashSet();
        foreach (var target in context.WorkflowExecutionContext.ActivityExecutionContexts.ToArray())
            if (subscribers.Contains(target.Activity.Id) && target.Id != context.Id && target.Status is ActivityStatus.Pending or ActivityStatus.Running)
                await Cancel(target);
        // Future activations observe the same latch before resolving inputs or dispatching work.
        // Completed effects are deliberately untouched. No retry is inferred from cancellation.
    }

    internal static bool Settled(ActivityExecutionContext context)
    {
        var ancestors = new HashSet<string>();
        for (var current = context; current != null; current = current.ParentActivityExecutionContext) ancestors.Add(current.Id);
        return !context.WorkflowExecutionContext.Scheduler.HasAny &&
            !context.WorkflowExecutionContext.ActivityExecutionContexts.Any(c => !ancestors.Contains(c.Id) && c.Activity is not SettlementBlock && c.Status is ActivityStatus.Pending or ActivityStatus.Running or ActivityStatus.Faulted) &&
            !context.GetRequiredService<IWorkflowInvocations>().HasUnsettledChildren(context.ExecutionRunId()) &&
            !context.GetRequiredService<IRunDispatch>().Ambiguous(context.ExecutionRunId());
    }
}
