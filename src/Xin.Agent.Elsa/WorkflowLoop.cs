using System.Text.Json;
using Elsa.Expressions.Contracts;
using Elsa.Expressions.Models;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Xin.Agent.Core;

namespace Xin.Agent.Workflows;

// Native While owns iteration scheduling. Each body is an ordinary pinned callable invocation.
[Activity("Xin")]
public sealed class LoopBlock : WorkflowBlock
{
    [Port]
    public IActivity Iterations { get; set; } = default!;

    internal WorkflowRow Configuration(ActivityExecutionContext context) => Row(context);

    internal async ValueTask Start(ActivityExecutionContext context, JsonElement input)
    {
        context.SetProperty("configuredRow", JsonSerializer.Serialize(Row(context), WorkflowDesign.Json));
        context.SetProperty("loopInput", input.GetRawText());
        context.SetProperty("loopContinue", true);
        await context.ScheduleActivityAsync(Iterations, Completed);
    }

    private async ValueTask Completed(ActivityCompletedContext completed)
    {
        var context = completed.TargetContext;
        var row = Row(context);
        if (context.GetProperty<string>("loopOperation") is { } operation)
        {
            await Propagate(context, row, JsonSerializer.Deserialize<OperationalValue<JsonElement>>(operation, WorkflowDesign.Json));
            return;
        }
        var outcome = context.GetProperty<string>("loopOutcome") ?? throw new InvalidDataException("Missing loop terminal outcome.");
        var value = context.GetProperty<string>("loopResult") ?? throw new InvalidDataException("Missing loop result.");
        if (outcome == "failed")
        {
            await Fail(context, row, "child_failed", "child_failed");
            return;
        }
        await Follow(context, row, value, [outcome]);
    }
}

// This is an internal native port activity, never an independently authorable block.
[Activity("Xin")]
public sealed class LoopIterationBlock : WorkflowBlock
{
    private static ActivityExecutionContext Owner(ActivityExecutionContext context)
    {
        for (var parent = context.ParentActivityExecutionContext; parent != null; parent = parent.ParentActivityExecutionContext)
            if (parent.Activity is LoopBlock) return parent;
        throw new InvalidDataException("Loop iteration has no native owner.");
    }

    protected override ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var owner = Owner(context);
        var row = ((LoopBlock)owner.Activity).Configuration(owner);
        var catalog = context.GetRequiredService<Catalog>();
        if (!catalog.TryCallable(row.Tools![0], out var target)) throw new InvalidDataException("Pinned loop body unavailable.");
        var run = context.ExecutionRunId();
        var db = context.GetRequiredService<IBlockState>();
        db.BeginVisit(run, context.Id, row);
        db.RouteInput(run, row.Id, context.Activity.Id, "", null, false);
        var input = JsonSerializer.Deserialize<JsonElement>(owner.GetProperty<string>("loopInput")!);
        db.VisitInput(context.Id, "input", input.GetRawText());
        var bookmark = WorkflowCall.WaitId(run, context.Id);
        context.GetRequiredService<IWorkflowInvocations>().BeginCalls(run, context.Id, bookmark, [new("iteration", target.Binding, target.Input.Encode(input))]);
        context.CreateBookmark(new CreateBookmarkArgs { BookmarkId = bookmark, Callback = Resume });
        return ValueTask.CompletedTask;
    }

    private async ValueTask Resume(ActivityExecutionContext context)
    {
        var owner = Owner(context);
        var row = ((LoopBlock)owner.Activity).Configuration(owner);
        var receipt = context.GetRequiredService<IWorkflowInvocations>().Consume(context.ExecutionRunId(), context.Id).Single();
        if (receipt.Operational is { } operation)
        {
            if (receipt.State is not ("failed" or "cancelled") || receipt.InvalidOutput) throw new InvalidDataException("Invalid operational receipt.");
            owner.SetProperty("loopContinue", false);
            owner.SetProperty("loopOperation", JsonSerializer.Serialize(operation, WorkflowDesign.Json));
            await context.CompleteActivityAsync();
            return;
        }
        if (receipt.State is "cancelled" or "uncertain" or "interrupted") throw new InvalidOperationException("child_" + receipt.State);
        var catalog = context.GetRequiredService<Catalog>();
        if (!catalog.TryCallable(row.Tools![0], out var target)) throw new InvalidDataException("Pinned loop body unavailable.");
        if (receipt.State != "completed")
        {
            owner.SetProperty("loopContinue", false);
            owner.SetProperty("loopOutcome", "failed");
            owner.SetProperty("loopResult", JsonSerializer.Serialize(new { code = "child_failed", message = "The loop body did not complete successfully.", evidence = new { runId = context.ExecutionRunId(), visitId = context.Id } }));
        }
        else
        {
            var value = (JsonElement)target.DecodeResult(receipt.Outcome, receipt.Output!);
            var repeat = receipt.Outcome == row.RepeatOutcome;
            owner.SetProperty("loopContinue", repeat);
            if (repeat) owner.SetProperty("loopInput", value.GetRawText());
            else
            {
                owner.SetProperty("loopOutcome", WorkflowOutcome.PortId(row.Id, receipt.Outcome!));
                owner.SetProperty("loopResult", value.GetRawText());
            }
            context.GetRequiredService<IBlockState>().VisitOutput(context.Id, value.GetRawText());
        }
        await context.CompleteActivityAsync();
    }
}

internal sealed class LoopCondition : IExpressionDescriptorProvider, IExpressionHandler
{
    public IEnumerable<ExpressionDescriptor> GetDescriptors() => [new()
    {
        Type = "XinLoopContinue", DisplayName = "Native loop continuation", IsBrowsable = false, HandlerFactory = _ => this
    }];

    public ValueTask<object?> EvaluateAsync(Expression expression, Type returnType, ExpressionExecutionContext context, ExpressionEvaluatorOptions options)
    {
        var owner = context.GetActivityExecutionContext().ParentActivityExecutionContext;
        if (owner?.Activity is not LoopBlock || returnType != typeof(bool) || expression.Value != null)
            throw new InvalidDataException("Invalid native Loop condition.");
        return ValueTask.FromResult<object?>(owner.GetProperty<bool>("loopContinue"));
    }
}
