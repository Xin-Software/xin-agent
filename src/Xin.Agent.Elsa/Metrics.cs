using Xin.Agent.Core;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;

namespace Xin.Agent.Workflows;

[Activity("Xin")]
public sealed class Inspect : CodeActivity
{
    [Input] public Input<string> Section { get; set; } = default!;
    protected override void Execute(ActivityExecutionContext context)
    {
        var result = context.GetRequiredService<IExecutionJournal>().Inspect(context.ExecutionRunId(), Section.Get(context)!);
        context.WorkflowExecutionContext.Output["result"] = JsonSerializer.Serialize(result, JsonSerializerOptions.Web);
    }
}
