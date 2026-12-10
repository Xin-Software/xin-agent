using Xin.Agent.Core;
using Elsa.Features.Services;
using Elsa.Workflows.Attributes;
using System.Globalization;
using Elsa.Extensions;
using Elsa.Workflows;

namespace Xin.Agent.Workflows;

public static class WorkflowActivities
{
    public static void AddWorkflowActivities(this IModule module)
    {
        module.AddWorkflowActivity<CallWorkflow>(new("Call workflow", ["text", "tools"], ["done"], ["input"], ["result"]));
        module.AddWorkflowActivity<TextInput>(new("Text input", ["text"], ["done"], [], ["answer"], true));
        module.AddWorkflowActivity<ChoiceInput>(new("Choice", ["text"], ["Option A", "Option B"], [], ["answer"], true, true));
        module.AddWorkflowActivity<ConfirmationInput>(new("Confirmation", ["text"], ["approve", "reject"], [], ["answer"], true));
        module.AddWorkflowActivity<ConditionBlock>(new("Condition", ["text", "op", "operand"], ["true", "false"], ["value"], ["result"]));
        module.AddWorkflowActivity<SetVariableBlock>(new("Set variable", ["text", "op", "variable", "variableScope"], ["done"], [], ["result"]));
        module.AddWorkflowActivity<CoalesceBlock>(new("Coalesce", ["text"], ["done"], ["values"], ["result"]));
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
