using Xin.Agent.Core;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Elsa.Extensions;
using Elsa.Workflows;

namespace Xin.Agent.Workflows;

public sealed class ActivityEvidence(Catalog catalog) : IActivityExecutionPipelineContributor
{
    public int Order => int.MaxValue;
    public void Configure(IActivityExecutionPipelineBuilder pipeline) => pipeline.Insert(0, next => async context =>
    {
        if (context.Activity is AsyncOperationBlock && !context.GetIsBackgroundExecution() && context.WorkflowExecutionContext.ExecuteDelegate != null)
            context.WorkflowExecutionContext.TransientProperties["Xin:OperationResumed"] = true;
        var run = context.ExecutionRunId();
        var store = context.GetRequiredService<IExecutionRecords>();
        var activity = context.Activity.Id;
        var occurrence = context.Id;
        var operationOwner = context.Activity is AsyncOperationBlock ? context.ParentActivityExecutionContext : null;
        var phase = operationOwner == null ? null : context.GetIsBackgroundExecution() ? "background" :
            context.WorkflowExecutionContext.ExecuteDelegate != null ? "delivery" : "dispatch";
        void Record(string type, double? duration = null) => store.RecordActivity(run, activity, occurrence, type, duration,
            operationOwner?.Id, operationOwner?.Activity.Id, phase, context.Activity is WorkflowBlock);
        var previous = catalog.CurrentBlock.Value;
        if (context.Activity is WorkflowBlock) catalog.CurrentBlock.Value = (run, activity, occurrence);
        Record("activity.started");
        using var span = Observability.Source.StartActivity("workflow.activity");
        span?.SetTag("xin.activity.id", activity);
        var started = Stopwatch.GetTimestamp();
        try
        {
            await next(context);
            var status = context.Status.ToString();
            Record(status switch
            {
                "Faulted" => "activity.failed",
                "Completed" when context.GetProperty<string>("operationalCase") is { } operational => "activity.operational_" + operational,
                "Completed" => "activity.completed",
                "Canceled" or "Cancelled" => "activity.cancelled",
                _ => "activity.waiting"
            }, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch
        {
            Record("activity.failed", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }
        finally { catalog.CurrentBlock.Value = previous; Observability.Durations.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds); }
    });
}
