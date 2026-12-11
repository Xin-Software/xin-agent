using Xin.Agent.Core;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;

namespace Xin.Agent.Workflows;

public static class ExecutionIdentity
{
    // Old inline child instances share their historical ledger. New children have their own runs.
    public static string ExecutionRunId(this ActivityExecutionContext context) =>
        context.GetRequiredService<IRunDispatch>().ExecutionRunId(context.WorkflowExecutionContext.Id);
}

[Activity("Xin")]
public sealed class InvokePinned : Activity
{
    [Input]
    public Input<string> DefinitionVersion { get; set; } = default!;

    public static void Register(Catalog catalog) => catalog.RegisterLegacyActivity("Xin.InvokePinned", node =>
    {
        Fields.Object(node, "id", "type", "version", "definitionVersion");
        var pin = node.GetProperty("definitionVersion");
        Fields.Object(pin, "typeName", "expression");
        var expression = pin.GetProperty("expression");
        Fields.Object(expression, "type", "value");
        if (Fields.Text(pin, "typeName", 32) != "String" || Fields.Text(expression, "type", 32) != "Literal" ||
            Fields.Text(expression, "value", 256) is not { } value)
            throw new InvalidDataException("invalid_call_binding");
        Resolve(catalog, value);
    });

    private static CallableWorkflow Resolve(Catalog catalog, string value)
    {
        if (catalog.TryCallable(value, out var binding)) return binding;
        if (catalog.LegacyCalls.TryGetValue(value, out var compatibility)) return compatibility;
        var matches = catalog.MatchingContracts(value).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : throw new InvalidDataException("expected_exact_callable_binding");
    }

    protected override ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var catalog = context.GetRequiredService<Catalog>();
        if (
            context
                .GetRequiredService<IWorkflowInvocations>()
                .HistoricalChild(context.ExecutionRunId(), context.Id)
        )
        {
            context
                .GetRequiredService<IResourceAccounting>()
                .SetReason(context.ExecutionRunId(), "legacy_child_reconciliation_required");
            throw new InvalidOperationException("legacy_child_reconciliation_required");
        }
        var version = DefinitionVersion.Get(context);
        var target = Resolve(catalog, version);
        var input =
            context.WorkflowExecutionContext.Output.GetValueOrDefault("result") as string
            ?? context.GetWorkflowInput<string>("prompt")
            ?? "";
        var bookmark = WorkflowCall.WaitId(context.ExecutionRunId(), context.Id);
        context
            .GetRequiredService<IWorkflowInvocations>()
            .BeginCalls(
                context.ExecutionRunId(),
                context.Id,
                bookmark,
                [new("direct", target.Binding, input)]
            );
        context.CreateBookmark(new CreateBookmarkArgs { BookmarkId = bookmark, Callback = Resume });
        return ValueTask.CompletedTask;
    }

    private async ValueTask Resume(ActivityExecutionContext context)
    {
        var calls = context.GetRequiredService<IWorkflowInvocations>();
        var receipt = calls.Consume(context.ExecutionRunId(), context.Id).Single();
        if (receipt.State != "completed")
            throw new InvalidOperationException("child_" + receipt.State);
        context.WorkflowExecutionContext.Output["result"] = receipt.Output!;
        await context.CompleteActivityAsync();
    }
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
        if (receipt.State == "completed")
        {
            var row = Row(context);
            var catalog = context.GetRequiredService<Catalog>();
            if (!catalog.TryCallable(receipt.Binding, out var target)) throw new InvalidDataException("callable_unavailable");
            var outcome = target.Outcomes == null ? "done" : WorkflowOutcome.PortId(row.Id, receipt.Outcome ?? throw new InvalidDataException("missing_callable_outcome"));
            await ResumeChecked(context, row, () => Follow(context, row, receipt.Output!, [outcome]));
        }
        else
            await Fail(context, Row(context), "child_" + receipt.State);
    }
}
