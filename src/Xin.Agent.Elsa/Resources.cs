using Xin.Agent.Core;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;

namespace Xin.Agent.Workflows;

[Activity("Xin")]
[Elsa.Workflows.Activities.Flowchart.Attributes.FlowNode("Done")]
public sealed class ReadSkill : ModuleActivity<string, string>
{
    protected override ValueTask<(string Result, string Outcome)> Evaluate(ActivityExecutionContext context, string id)
    {
        var (resource, content) = context.GetRequiredService<Skills>().Read(id);
        context.GetRequiredService<IResourceUse>().RecordResource(context.ExecutionRunId(), resource);
        return ValueTask.FromResult((content, "Done"));
    }
}
