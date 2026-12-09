using System.Diagnostics;
using System.Diagnostics.Metrics;
using Elsa.Extensions;
using Elsa.Workflows;

namespace Xin.Agent.Service;

public static class Observability
{
    internal static readonly AsyncLocal<(string Run, string Block, string Visit)?> CurrentBlock = new();
    public const string Name = "Xin.Agent";
    public static readonly ActivitySource Source = new(Name);
    public static readonly Meter Meter = new(Name);
    public static readonly Counter<long> Transitions = Meter.CreateCounter<long>("xin.run.transitions");
    public static readonly Histogram<double> Durations = Meter.CreateHistogram<double>("xin.activity.duration", "ms");
}

public sealed class ActivityEvidence : IActivityExecutionPipelineContributor
{
    public int Order => int.MaxValue;
    public void Configure(IActivityExecutionPipelineBuilder pipeline) => pipeline.Insert(0, next => async context =>
    {
        var run = context.RootRun();
        var store = context.GetRequiredService<RunStore>();
        var activity = context.Activity.Id;
        var occurrence = context.Id;
        var previous = Observability.CurrentBlock.Value;
        if (context.Activity is WorkflowBlock) Observability.CurrentBlock.Value = (run, activity, occurrence);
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
        finally { Observability.CurrentBlock.Value = previous; Observability.Durations.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds); }
    });
}

public sealed partial class RunStore
{
    public void RecordActivity(string run, string activity, string occurrence, string type, double? durationMs = null) => Write(() =>
    {
        if (type == "activity.started" && Convert.ToInt64(Scalar("SELECT count(*) FROM journal WHERE run=$0 AND type='activity.started'", run)) >= Limits.Activities)
            throw new InvalidOperationException("activity_limit");
        var count = Exec("""
            INSERT INTO journal(run,seq,occurred,type,activity,occurrence)
            SELECT $0,COALESCE(MAX(seq),0)+1,$1,$2,$3,$4 FROM journal WHERE run=$0
            """, run, Now(), type, activity, occurrence);
        if (durationMs.HasValue) Payload(run, new { durationMs });
        return count;
    });
}
