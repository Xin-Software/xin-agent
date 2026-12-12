using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using Xin.Agent.Core;

namespace Xin.Agent.Workflows;

// All authored workflows use Elsa's native token scheduling.
// This adapter does not schedule activities or track input readiness.
public sealed class FlowchartExecution(Catalog catalog) : IActivityExecutionPipelineContributor
{
    public int Order => int.MaxValue;

    public void Configure(IActivityExecutionPipelineBuilder pipeline) => pipeline.Insert(0, next => async context =>
    {
        if (context.Activity is Flowchart)
        {
            var run = context.ExecutionRunId();
            var version = context.GetRequiredService<IBlockState>().BlockVersion(run);
            if (catalog.DesignFor(version) is { } graph)
            {
                WorkflowValues.Initialize(context, graph);
                context.WorkflowExecutionContext.Properties[Flowchart.ExecutionModePropertyKey] =
                    FlowchartExecutionMode.TokenBased;
            }
        }
        await next(context);
    });
}
