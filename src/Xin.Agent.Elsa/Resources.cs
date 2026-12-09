using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;

namespace Xin.Agent.Service;

[Activity("Xin")]
public sealed class ReadSkill : CodeActivity
{
    protected override void Execute(ActivityExecutionContext context)
    {
        var id = context.GetWorkflowInput<string>("prompt") ?? "";
        var (resource, content) = context.GetRequiredService<Skills>().Read(id);
        context.GetRequiredService<IResourceUse>().RecordResource(context.RootRun(), resource);
        context.WorkflowExecutionContext.Output["result"] = content;
    }
}
