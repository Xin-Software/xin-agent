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

    internal const string OperationBookmark = "Xin.OperationCancellation";

    internal static async ValueTask Request(ActivityExecutionContext context, WorkflowDesign graph, WorkflowRow row)
    {
        var source = row.CancellationSources!.Order(StringComparer.Ordinal).First(Read(context).Contains);
        context.SetProperty("operationCancellation", source);
        context.GetRequiredService<IBlockState>().BeginVisit(context.ExecutionRunId(), context.Id, row);
        if (context.Children.Any(child => child.Activity is AsyncOperationBlock && child.Status is ActivityStatus.Pending or ActivityStatus.Running))
        {
            context.GetRequiredService<OperationTokens>().Signal(context.ExecutionRunId(), source);
            return;
        }
        var visits = Descendants(context).Select(c => c.Id).ToArray();
        context.SetProperty("operationVisits", JsonSerializer.Serialize(visits));
        context.GetRequiredService<IBlockState>().CancelVisit(context.ExecutionRunId(), context.Id);
        foreach (var child in context.Children.ToArray())
        {
            await CancelOwned(child);
        }
        context.ClearBookmarks();
        if (visits.Any(visit => context.GetRequiredService<IWorkflowInvocations>().HasUnsettledChildren(context.ExecutionRunId(), visit)))
            context.CreateBookmark(new Elsa.Workflows.Models.CreateBookmarkArgs
            {
                BookmarkName = OperationBookmark,
                Callback = ((WorkflowBlock)context.Activity).ResumeOperationCancellation,
                Stimulus = JsonSerializer.SerializeToElement(new { visits })
            });
        else await Complete(context, graph, row);
    }

    private static IEnumerable<ActivityExecutionContext> Descendants(ActivityExecutionContext context) =>
        new[] { context }.Concat(context.Children.SelectMany(Descendants));

    private static async ValueTask CancelOwned(ActivityExecutionContext child)
    {
        foreach (var nested in child.Children.ToArray()) await CancelOwned(nested);
        child.GetRequiredService<IBlockState>().CancelVisit(child.ExecutionRunId(), child.Id);
        await child.CancelActivityAsync();
    }

    internal static async ValueTask Complete(ActivityExecutionContext context, WorkflowDesign graph, WorkflowRow row)
    {
        var visits = JsonSerializer.Deserialize<string[]>(context.GetProperty<string>("operationVisits") ?? "[]")!;
        if (visits.Length == 0 || visits.Any(visit => context.GetRequiredService<IRunDispatch>().OperationUncertain(context.ExecutionRunId(), visit)))
            throw new InvalidOperationException("Cancellation has not safely settled.");
        var source = context.GetProperty<string>("operationCancellation") ?? throw new InvalidOperationException("Missing cancellation request.");
        context.GetRequiredService<IBlockState>().BlockEvent(context.ExecutionRunId(), row.Id, context.Id, "operation.cancellation_settled", new { source });
        await WorkflowBlock.Propagate(context, row, new OperationalCancelled(source, new(context.ExecutionRunId(), context.Id)), true);
    }

    internal static async ValueTask Signal(ActivityExecutionContext context, WorkflowDesign graph, WorkflowRow source)
    {
        var signals = Read(context);
        var first = signals.Add(source.Id);
        context.WorkflowExecutionContext.SetProperty(Signals, JsonSerializer.Serialize(signals));
        if (first) context.GetRequiredService<IBlockState>().BlockEvent(context.ExecutionRunId(), source.Id, context.Id,
            "cancellation.requested", new
            {
                source = source.Id,
                winner = source.Kind == "Race" && context.WorkflowExecutionContext.GetProperty<string>("Xin:Race:" + source.Id) is { } winner
                    ? JsonSerializer.Deserialize<JsonElement>(winner) : (JsonElement?)null
            });
        var subscribers = graph.Rows.Where(row => row.CancellationSources?.Contains(source.Id) == true).Select(row => row.Id).ToHashSet();
        foreach (var target in context.WorkflowExecutionContext.ActivityExecutionContexts.ToArray())
            if (subscribers.Contains(target.Activity.Id) && target.Id != context.Id && target.Status == ActivityStatus.Running)
                await Request(target, graph, graph.Rows.Single(r => r.Id == target.Activity.Id));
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
