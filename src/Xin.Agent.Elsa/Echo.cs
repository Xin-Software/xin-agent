using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;

namespace Xin.Agent.Workflows;

[Activity("Xin")]
public sealed class Echo : CodeActivity
{
    protected override void Execute(ActivityExecutionContext context) =>
        context.WorkflowExecutionContext.Output["result"] = context.GetWorkflowInput<string>("prompt")
            ?? throw new InvalidOperationException("Missing workflow input");
}
