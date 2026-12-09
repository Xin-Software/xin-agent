using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;

namespace Xin.Agent.Service;

[Activity("Xin")]
public sealed class BudgetAvailable : CodeActivity<bool>
{
    protected override void Execute(ActivityExecutionContext context)
    {
        var snapshot = context.GetRequiredService<IExecutionJournal>().Snapshot(context.RootRun());
        context.SetResult(snapshot.RemainingCalls > 0 && snapshot.Usage.Unsettled == 0);
    }
}

[Activity("Xin")]
public sealed class ReadEvidence : CodeActivity
{
    protected override void Execute(ActivityExecutionContext context)
    {
        var current = context.GetRequiredService<IExecutionJournal>().Snapshot(context.RootRun());
        context.WorkflowExecutionContext.Output["result"] = JsonSerializer.Serialize(current, JsonSerializerOptions.Web);
    }
}
