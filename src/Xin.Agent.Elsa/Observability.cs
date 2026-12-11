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
        var store = context.GetRequiredService<IExecutionJournal>();
        var activity = context.Activity.Id;
        var occurrence = context.Id;
        var previous = catalog.CurrentBlock.Value;
        if (context.Activity is WorkflowBlock) catalog.CurrentBlock.Value = (run, activity, occurrence);
        store.RecordActivity(run, activity, occurrence, "activity.started");
        using var span = Observability.Source.StartActivity("workflow.activity");
        span?.SetTag("xin.activity.id", activity);
        var started = Stopwatch.GetTimestamp();
        try
        {
            await next(context);
            var status = context.Status.ToString();
            store.RecordActivity(run, activity, occurrence, status switch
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
            store.RecordActivity(run, activity, occurrence, "activity.failed", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }
        finally { catalog.CurrentBlock.Value = previous; Observability.Durations.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds); }
    });
}
