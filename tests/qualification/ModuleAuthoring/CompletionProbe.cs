using System.Diagnostics;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Features.Abstractions;
using Elsa.Features.Attributes;
using Elsa.Features.Services;
using Elsa.Mediator.Contracts;
using Elsa.Workflows;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Features;
using Elsa.Workflows.Runtime.Notifications;
using Xin.Agent.Core;
using Xin.Agent.Workflows;

namespace Qualification;

internal sealed class CompletionProbe : IXinModule
{
    public void Configure(IServiceCollection services, Catalog catalog, string stateDirectory, IConfiguration config)
    {
        var samples = new CompletionSamples(Path.Combine(stateDirectory, "completion-timeline.jsonl"));
        services.AddSingleton(samples);
        AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
        {
            if (e.Exception is HttpRequestException or OperationCanceledException or System.ClientModel.ClientResultException)
                samples.Record("exception." + e.Exception.GetType().Name, activity: e.Exception.GetBaseException().GetType().Name + ": " + e.Exception.GetBaseException().Message);
        };
        services.AddSingleton<IActivityExecutionPipelineContributor, CompletionContributor>();
        services.AddNotificationHandler<CompletionNotifications, WorkflowStateCommitted>();
        services.AddNotificationHandler<CompletionNotifications, BackgroundActivityExecutionCompleted>();
    }
    public void RegisterActivities(IModule module) => module.Configure<CompletionProbeFeature>();
}
[DependsOn(typeof(WorkflowRuntimeFeature))]
internal sealed class CompletionProbeFeature(IModule module) : FeatureBase(module)
{
    public override void Apply()
    {
        Services.Decorate<IBookmarkQueue, TimedQueue>();
        Services.Decorate<IBookmarkQueueProcessor, TimedProcessor>();
    }
}
internal sealed record CompletionSamples(string Path)
{
    private readonly object sync = new();
    public void Record(string phase, string? run = null, string? activity = null, string? occurrence = null)
    {
        lock (sync) File.AppendAllText(Path, JsonSerializer.Serialize(new { phase, run, activity, occurrence, ticks = Stopwatch.GetTimestamp(), frequency = Stopwatch.Frequency, at = DateTimeOffset.UtcNow }) + "\n");
    }
}
internal sealed class TimedQueue(IBookmarkQueue inner, CompletionSamples samples) : IBookmarkQueue
{
    public async Task EnqueueAsync(NewBookmarkQueueItem item, CancellationToken cancellationToken = default)
    {
        samples.Record("enqueue.begin", item.WorkflowInstanceId);
        await inner.EnqueueAsync(item, cancellationToken);
        samples.Record("enqueue.persisted-signalled", item.WorkflowInstanceId);
    }
}
internal sealed class TimedProcessor(IBookmarkQueueProcessor inner, CompletionSamples samples) : IBookmarkQueueProcessor
{
    public async Task ProcessAsync(CancellationToken cancellationToken = default)
    {
        samples.Record("queue.process.begin");
        await inner.ProcessAsync(cancellationToken);
        samples.Record("queue.process.end");
    }
}
internal sealed class CompletionContributor(CompletionSamples samples) : IActivityExecutionPipelineContributor
{
    public int Order => int.MaxValue;
    public void Configure(IActivityExecutionPipelineBuilder pipeline) => pipeline.Insert(0, next => async context =>
    {
        samples.Record("activity.begin", context.WorkflowExecutionContext.Id, context.Activity.GetType().Name, context.Id);
        await next(context);
        samples.Record("activity.end", context.WorkflowExecutionContext.Id, context.Activity.GetType().Name, context.Id);
    });
}
internal sealed class CompletionNotifications(CompletionSamples samples) : INotificationHandler<WorkflowStateCommitted>, INotificationHandler<BackgroundActivityExecutionCompleted>
{
    public Task HandleAsync(WorkflowStateCommitted notification, CancellationToken cancellationToken)
    {
        samples.Record("state.committed", notification.WorkflowExecutionContext.Id);
        return Task.CompletedTask;
    }
    public Task HandleAsync(BackgroundActivityExecutionCompleted notification, CancellationToken cancellationToken)
    {
        var c = notification.ActivityExecutionContext;
        samples.Record("background.completed", c.WorkflowExecutionContext.Id, c.Activity.GetType().Name, c.Id);
        return Task.CompletedTask;
    }
}
