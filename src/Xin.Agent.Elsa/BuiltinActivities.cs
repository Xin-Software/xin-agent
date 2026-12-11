using Xin.Agent.Core;
using Elsa.Features.Services;
using Elsa.Workflows.Attributes;
using System.Globalization;
using Elsa.Extensions;
using Elsa.Workflows;
using Microsoft.Extensions.DependencyInjection;

namespace Xin.Agent.Workflows;

public static class WorkflowActivities
{
    public static void AddWorkflowActivities(this IModule module)
    {
        module.AddWorkflowActivity<WorkflowInputBlock>(new("Workflow Input", [], ["done"], [], ["result"]));
        module.AddWorkflowActivity<ReturnBlock>(new("Return", [], ["done"], ["value"], ["result"]));
        module.AddWorkflowActivity<CallWorkflow>(new("Call workflow", ["text", "tools"], ["done"], ["input"], ["result"]));
        module.AddWorkflowActivity<TextInput>(new("Text input", ["text"], ["done"], [], ["answer"], true));
        module.AddWorkflowActivity<ChoiceInput>(new("Choice", ["text"], ["Option A", "Option B"], [], ["answer"], true, true));
        module.AddWorkflowActivity<ConfirmationInput>(new("Confirmation", ["text"], ["approve", "reject"], [], ["answer"], true));
        module.AddWorkflowActivity<ConditionBlock>(new("Condition", ["text", "op", "operand"], ["true", "false"], ["value"], ["result"]));
        module.AddWorkflowActivity<SetVariableBlock>(new("Set variable", ["text", "op", "variable", "variableScope"], ["done"], [], ["result"]));
        module.AddWorkflowActivity<ConstructObjectBlock>(new("Construct Object", [], ["done"], ["properties"], ["result"]));
        module.AddWorkflowActivity<ConstructArrayBlock>(new("Construct Array", [], ["done"], ["items"], ["result"]));
        module.AddWorkflowActivity<FormatTextBlock>(new("Format text", [], ["done"], ["values"], ["result"]));
        module.AddWorkflowActivity<ConvertValueBlock>(new("Convert", [], ["done"], ["value"], ["result"]));
        module.AddWorkflowActivity<FallbackBlock>(new("Fallback", [], ["done"], ["value"], ["result"]));
        module.AddWorkflowActivity<CoalesceBlock>(new("Coalesce", ["text"], ["done"], ["values"], ["result"]));
        module.AddWorkflowActivity<LoopBlock>(new("Loop", ["tools"], [], ["initial state"], ["result"], DynamicExits: true));
        module.AddActivity<LoopIterationBlock>();
        module.AddActivity<Elsa.Workflows.Activities.While>();
        module.Services.AddSingleton<Elsa.Expressions.Contracts.IExpressionDescriptorProvider, LoopCondition>();
        module.AddWorkflowActivity<CancelBlock>(new("Cancel", [], ["done"], [], ["result"]));
        module.AddWorkflowActivity<RaceBlock>(new("Race", [], [], [], ["winner"], DynamicExits: true));
        module.AddWorkflowActivity<SettlementBlock>(new("Wait for settlement", [], ["done"], [], ["result"]));
        module.AddWorkflowActivity<MergeBlock>(new("Merge", [], ["done"], [], []));
        module.AddWorkflowActivity<JoinBlock>(new("Join", [], ["done"], [], []));
        module.AddWorkflowActivity<ParallelBlock>(new("Parallel", [], ["Branch A", "Branch B"], [], [], false, true));
    }
}

[Activity("Xin")]
public sealed class TextInput : WorkflowBlock;

[Activity("Xin")]
public sealed class ChoiceInput : WorkflowBlock;

[Activity("Xin")]
public sealed class ConfirmationInput : WorkflowBlock;

[Activity("Xin")]
public sealed class ConditionBlock : WorkflowBlock
{
    protected override ValueTask<(string, string[])> EvaluateAsync(ActivityExecutionContext context, WorkflowRow row,
        Dictionary<string, string> values, Func<string, string> expand) => ValueTask.FromResult(Compare(row, expand));

    internal static (string, string[]) Compare(WorkflowRow row, Func<string, string> expand)
    {
        var left = expand(row.Text);
        var right = expand(row.Operand ?? "");
        var matches = row.Op switch
        {
            "equals" => left == right,
            "greater" => Number(left) > Number(right),
            _ => Number(left) >= Number(right)
        };
        var outcome = matches ? "true" : "false";
        return (outcome, [outcome]);
    }
}

[Activity("Xin")]
public sealed class SetVariableBlock : WorkflowBlock
{
    protected override ValueTask<(string, string[])> EvaluateAsync(ActivityExecutionContext context, WorkflowRow row,
        Dictionary<string, string> values, Func<string, string> expand) => ValueTask.FromResult(Assign(context, row, values, expand));

    internal static (string, string[]) Assign(ActivityExecutionContext context, WorkflowRow row,
        Dictionary<string, string> values, Func<string, string> expand)
    {
        var key = "vars." + row.Variable;
        var output = expand(row.Text);
        if (row.VariableScope == "session")
        {
            var staged = context.GetRequiredService<IBlockState>().AssignSessionVariable(context.ExecutionRunId(), context.Id, row.Variable!, output, row.Op == "add");
            return (staged, ["done"]);
        }
        if (row.Op == "add") output = (Number(values.GetValueOrDefault(key, "0")) + Number(output)).ToString(CultureInfo.InvariantCulture);
        context.GetRequiredService<IBlockState>().PutBlockValue(context.ExecutionRunId(), key, output);
        return (output, ["done"]);
    }
}

[Activity("Xin")]
public sealed class CoalesceBlock : ModuleActivity
{
    public override ValueTask<(string Output, string Outcome)> InvokeAsync(ActivityExecutionContext context, string input) =>
        ValueTask.FromResult((input, "done"));
}

[Activity("Xin")]
public sealed class ParallelBlock : WorkflowBlock
{
    protected override ValueTask<(string, string[])> EvaluateAsync(ActivityExecutionContext context, WorkflowRow row,
        Dictionary<string, string> values, Func<string, string> expand) => ValueTask.FromResult(("", WorkflowDesign.Ports(row)));
}

[Activity("Xin")]
public sealed class WorkflowInputBlock : WorkflowBlock;

[Activity("Xin")]
public sealed class ReturnBlock : WorkflowBlock;


// Scheduling is performed by Elsa's pinned merge metadata before these activities execute.
[Activity("Xin")]
public sealed class MergeBlock : WorkflowBlock
{
    protected override ValueTask<(string, string[])> EvaluateAsync(ActivityExecutionContext context, WorkflowRow row,
        Dictionary<string, string> values, Func<string, string> expand) => ValueTask.FromResult(("null", new[] { "done" }));
}

[Activity("Xin")]
public sealed class JoinBlock : WorkflowBlock
{
    protected override ValueTask<(string, string[])> EvaluateAsync(ActivityExecutionContext context, WorkflowRow row,
        Dictionary<string, string> values, Func<string, string> expand) => ValueTask.FromResult(("null", new[] { "done" }));
}

// These activities consume already-available data; only Elsa execution connections activate them.
[Activity("Xin")]
public sealed class ConstructObjectBlock : WorkflowBlock;
[Activity("Xin")]
public sealed class ConstructArrayBlock : WorkflowBlock;
[Activity("Xin")]
public sealed class FormatTextBlock : WorkflowBlock;
[Activity("Xin")]
public sealed class ConvertValueBlock : WorkflowBlock;
[Activity("Xin")]
public sealed class FallbackBlock : WorkflowBlock;

[Activity("Xin")]
public sealed class CancelBlock : WorkflowBlock;
[Activity("Xin")]
public sealed class RaceBlock : WorkflowBlock;
[Activity("Xin")]
public sealed class SettlementBlock : WorkflowBlock;
