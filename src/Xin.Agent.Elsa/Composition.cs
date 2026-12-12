using Xin.Agent.Core;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;

namespace Xin.Agent.Workflows;

public static class ExecutionIdentity
{
    // Every callable invocation owns its native Elsa instance and ledger run.
    public static string ExecutionRunId(this ActivityExecutionContext context) =>
        context.WorkflowExecutionContext.Id;
}

[Activity("Xin")]
public sealed class CallWorkflow : WorkflowBlock
{
    protected override ValueTask<bool> Defer(
        ActivityExecutionContext context,
        WorkflowRow row,
        string input
    )
    {
        return BeginCall(context, row.Tools!.Single(), input, ResumeCall);
    }

    public static ValueTask<bool> BeginCall(ActivityExecutionContext context, string binding, string input,
        Elsa.Workflows.ExecuteActivityDelegate resume, bool tool = false)
    {
        var bookmark = WorkflowCall.WaitId(context.ExecutionRunId(), context.Id);
        context
            .GetRequiredService<IWorkflowInvocations>()
            .BeginCalls(context.ExecutionRunId(), context.Id, bookmark, [new("direct", binding, input)], tool);
        context.CreateBookmark(
            new CreateBookmarkArgs { BookmarkId = bookmark, Callback = resume }
        );
        return ValueTask.FromResult(true);
    }

    private async ValueTask ResumeCall(ActivityExecutionContext context)
    {
        var calls = context.GetRequiredService<IWorkflowInvocations>();
        var receipt = calls.Consume(context.ExecutionRunId(), context.Id).Single();
        if (receipt.Operational is { } operation)
        {
            if (receipt.State is not ("failed" or "cancelled") || receipt.InvalidOutput) throw new InvalidDataException("Invalid operational receipt.");
            await Propagate(context, Row(context), operation);
            return;
        }
        if (receipt.State == "completed")
        {
            var row = Row(context);
            var catalog = context.GetRequiredService<Catalog>();
            if (!catalog.TryCallable(receipt.Binding, out var target)) throw new InvalidDataException("callable_unavailable");
            var outcome = WorkflowOutcome.PortId(row.Id, receipt.Outcome ?? throw new InvalidDataException("missing_callable_outcome"));
            await ResumeChecked(context, row, () => Follow(context, row, receipt.Output!, [outcome]));
        }
        else
            await Fail(context, Row(context), "child_" + receipt.State);
    }
}
