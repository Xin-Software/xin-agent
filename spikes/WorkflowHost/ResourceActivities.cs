using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;

namespace Qualification;

public sealed record ResourceReference(string Type, string Id, int SchemaVersion, string Revision);

[Activity("Qualification")]
public sealed class SelectResource : CodeActivity<ResourceReference>
{
    protected override void Execute(ActivityExecutionContext context)
    {
        var alias = context.GetWorkflowInput<string>("alias");
        var selected = alias switch
        {
            "review" => new ResourceReference("prompt", "review-instructions", 1, "rev-7"),
            "draft" => new ResourceReference("prompt", "draft-instructions", 1, "rev-3"),
            _ => throw new InvalidOperationException($"Unknown qualification alias {alias}")
        };
        context.SetResult(selected);
    }
}

[Activity("Qualification")]
public sealed class ReadResource : CodeActivity
{
    [Input]
    public Input<ResourceReference> Reference { get; set; } = default!;

    protected override void Execute(ActivityExecutionContext context)
    {
        var reference = Reference.Get(context) ?? throw new InvalidOperationException("Missing selected resource");
        context.WorkflowExecutionContext.Output["resource"] = reference;
    }
}
