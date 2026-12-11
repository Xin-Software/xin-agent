using System.Collections.Concurrent;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Mediator.Contracts;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Runtime.Notifications;
using Xin.Agent.Core;

namespace Xin.Agent.Workflows;

// Runtime token handles only. Durable requests and completion are native workflow state.
public sealed class OperationTokens(ActiveRunRegistry runs) : IDisposable
{
    private sealed record Entry(string[] Sources, CancellationTokenSource Source)
    { public string? Signalled; }
    private readonly ConcurrentDictionary<(string Run, string Visit), Entry> active = new();
    private static readonly AsyncLocal<CancellationToken?> current = new();
    public static CancellationToken Token(ActivityExecutionContext context) => current.Value ?? context.CancellationToken;

    internal void Reserve(string run, string visit, string[] sources)
    {
        if (active.Count >= 256) throw new InvalidOperationException("Operation concurrency capacity exceeded.");
        var entry = new Entry(sources, new CancellationTokenSource());
        if (!active.TryAdd((run, visit), entry)) entry.Source.Dispose();
    }
    internal void Signal(string run, string source)
    {
        foreach (var (key, entry) in active)
            if (key.Run == run && entry.Sources.Contains(source))
                try { Interlocked.CompareExchange(ref entry.Signalled, source, null); entry.Source.Cancel(); } catch (ObjectDisposedException) { }
    }
    internal string SignalledSource(string run, string visit) => active.TryGetValue((run, visit), out var entry) && entry.Signalled != null
        ? entry.Signalled : throw new InvalidOperationException("Missing operation cancellation request.");

    internal async ValueTask<T> Invoke<T>(string run, string visit, CancellationToken native, Func<CancellationToken, ValueTask<T>> operation)
    {
        if (!active.TryGetValue((run, visit), out var entry)) throw new InvalidOperationException("Missing operation reservation; do not replay an interrupted operation.");
        using var activeRun = runs.RegisterOperation(run, visit, native);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(activeRun.Token, entry.Source.Token);
        using var authority = new OperationScope(run, visit, linked.Token);
        var prior = current.Value;
        current.Value = linked.Token;
        try { return await operation(linked.Token); }
        finally
        {
            current.Value = prior;
            if (active.TryRemove((run, visit), out var completed)) completed.Source.Dispose();
        }
    }
    public void Dispose()
    {
        foreach (var key in active.Keys)
            if (active.TryRemove(key, out var entry)) { entry.Source.Cancel(); entry.Source.Dispose(); }
    }
}

internal sealed record OperationOutput(string Value, string Outcome, string? InferenceBinding = null);

[Activity("Xin", Kind = ActivityKind.Task, RunAsynchronously = true)]
public sealed class AsyncOperationBlock : Activity
{
    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        if (!context.GetIsBackgroundExecution()) return;
        var owner = context.ParentActivityExecutionContext ?? throw new InvalidOperationException("Missing operation owner.");
        var block = (WorkflowBlock)owner.Activity;
        var run = owner.ExecutionRunId();
        var catalog = context.GetRequiredService<Catalog>();
        var prior = catalog.CurrentBlock.Value;
        catalog.CurrentBlock.Value = (run, owner.Activity.Id, owner.Id);
        try
        {
            var result = await context.GetRequiredService<OperationTokens>().Invoke(run, owner.Id, context.CancellationToken, async token =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    var output = await block.ExecuteOperation(owner, owner.GetProperty<string>("operationInput")!);
                    return (OperationalValue<OperationOutput>)new Successful<OperationOutput>(output with { InferenceBinding = owner.GetProperty<string>("inferenceBinding") });
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested && !context.CancellationToken.IsCancellationRequested)
                {
                    var dispatch = context.GetRequiredService<IRunDispatch>();
                    if (dispatch.OperationUncertain(run, owner.Id)) throw new InvalidOperationException("Operation cancellation has uncertain effects.");
                    var source = context.GetRequiredService<OperationTokens>().SignalledSource(run, owner.Id);
                    return new OperationalCancelled(source, new(run, owner.Id));
                }
                catch (Exception error) when (WorkflowBlock.KnownOperational(error))
                {
                    return WorkflowBlock.Failure(owner, error.Data.Contains("xin.value") ? "contract_invalid" : "activity_failed", error.Data["xin.diagnostic"] as string);
                }
            });
            context.SetProperty("operationResult", JsonSerializer.Serialize(result, WorkflowDesign.Json));
            await context.CompleteActivityAsync();
        }
        finally { catalog.CurrentBlock.Value = prior; }
    }
}

public sealed class OperationResumed(IRunDispatch dispatch, IExecutionRecords records) : INotificationHandler<BackgroundActivityExecutionCompleted>, INotificationHandler<WorkflowStateCommitted>
{
    public Task HandleAsync(BackgroundActivityExecutionCompleted notification, CancellationToken cancellationToken)
    {
        notification.ActivityExecutionContext.WorkflowExecutionContext.TransientProperties["Xin:OperationResumed"] = true;
        return Task.CompletedTask;
    }
    public Task HandleAsync(WorkflowStateCommitted notification, CancellationToken cancellationToken)
    {
        records.CheckpointObserved(notification.WorkflowExecutionContext.Id);
        if (notification.WorkflowExecutionContext.TransientProperties.ContainsKey("Xin:OperationResumed"))
            dispatch.ResumeOperation(notification.WorkflowExecutionContext.Id);
        return Task.CompletedTask;
    }
}

public partial class WorkflowBlock
{
    [Port] public IActivity? Operation { get; set; }
    internal WorkflowRow OperationRow(ActivityExecutionContext context) => Row(context);

    internal virtual async ValueTask<OperationOutput> ExecuteOperation(ActivityExecutionContext context, string input)
    {
        if (this is ITypedModuleActivity typed)
        {
            var (value, outcome) = await typed.InvokeValue(context, JsonSerializer.Deserialize<JsonElement>(input));
            return new(value.GetRawText(), outcome);
        }
        var output = await ((DynamicModuleActivity)this).InvokeAsync(context, input);
        return new(output.Output, output.Outcome);
    }

    internal async ValueTask StartOperation(ActivityExecutionContext context, WorkflowRow row, string input)
    {
        context.SetProperty("operationInput", input);
        context.GetRequiredService<OperationTokens>().Reserve(context.ExecutionRunId(), context.Id, row.CancellationSources ?? []);
        await context.ScheduleActivityAsync(Operation ?? throw new InvalidOperationException("Missing native operation port."), OperationCompleted);
    }

    internal virtual ValueTask CompleteOperation(ActivityExecutionContext context, OperationOutput output) =>
        Follow(context, Row(context), output.Value, [output.Outcome]);

    private async ValueTask OperationCompleted(ActivityCompletedContext completed)
    {
        var context = completed.TargetContext;
        using var authority = new OperationScope(context.ExecutionRunId(), context.Id, context.CancellationToken);
        var catalog = context.GetRequiredService<Catalog>();
        var prior = catalog.CurrentBlock.Value;
        catalog.CurrentBlock.Value = (context.ExecutionRunId(), context.Activity.Id, context.Id);
        try
        {
            var encoded = completed.ChildContext.GetProperty<string>("operationResult") ?? throw new InvalidOperationException("Missing native operation completion.");
            var result = JsonSerializer.Deserialize<OperationalValue<OperationOutput>>(encoded, WorkflowDesign.Json);
            switch (result)
            {
                case Successful<OperationOutput> success:
                    if (success.Value.InferenceBinding is { } binding)
                    {
                        var pinned = context.GetProperty<string>("inferenceBinding");
                        if (pinned != null && pinned != binding) throw new InvalidOperationException("Inference binding changed during operation.");
                        context.SetProperty("inferenceBinding", binding);
                    }
                    await ResumeChecked(context, Row(context), () => CompleteOperation(context, success.Value));
                    break;
                case OperationalFailure failure: await Propagate(context, Row(context), failure, true); break;
                case OperationalCancelled cancelled: await Propagate(context, Row(context), cancelled, true); break;
                default: throw new InvalidOperationException("Invalid native operation completion.");
            }
        }
        finally { catalog.CurrentBlock.Value = prior; }
    }
}
