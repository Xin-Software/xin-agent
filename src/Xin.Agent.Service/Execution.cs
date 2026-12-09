using System.Diagnostics;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Models;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Messages;

namespace Xin.Agent.Service;

[Activity("Xin")]
public sealed class Echo : CodeActivity
{
    protected override void Execute(ActivityExecutionContext context) =>
        context.WorkflowExecutionContext.Output["result"] = context.GetWorkflowInput<string>("prompt")
            ?? throw new InvalidOperationException("Missing workflow input");
}

public sealed class Execution(IServiceScopeFactory scopes, RunStore store, ILogger<Execution> log) : BackgroundService
{


    public static async Task PublishAsync(IServiceProvider services)
    {
        if (!Catalog.ShowExamples) return;
        var definitions = services.GetRequiredService<IWorkflowDefinitionStore>();
        var serializer = services.GetRequiredService<IActivitySerializer>();
        var importer = services.GetRequiredService<IWorkflowDefinitionImporter>();
        foreach (var (name, version) in Catalog.Builtins)
        {

            if (await definitions.FindAsync(new WorkflowDefinitionFilter { Id = version }) != null) continue;
            var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Definitions", name + ".json"));
            var model = serializer.Deserialize<WorkflowDefinitionModel>(text);
            var imported = await importer.ImportAsync(new SaveWorkflowDefinitionRequest { Model = model, Publish = true });
            if (!imported.Succeeded || imported.WorkflowDefinition.Id != version)
                throw new InvalidOperationException($"Cannot publish pinned definition {version}");
        }
    }

    public bool Ready { get; private set; }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using (var startup = scopes.CreateScope())
        {
            await PublishAsync(startup.ServiceProvider);
            await startup.ServiceProvider.GetRequiredService<WorkflowLibrary>().Initialize();
            var runtime = startup.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            var instances = startup.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            foreach (var run in store.Suspended())
            {
                var found = await instances.FindAsync(new WorkflowInstanceFilter { Id = run.RunId }, stoppingToken);
                if (found != null)
                {
                    var client = await runtime.CreateClientAsync(run.RunId);
                    var state = await client.ExportStateAsync(stoppingToken);
                    if (store.PolicyCurrent(run) && state.SubStatus == WorkflowSubStatus.Suspended && state.DefinitionVersionId == run.WorkflowVersion &&
                        ((WorkflowLibrary.DesignFor(run.WorkflowVersion) != null && store.HaveQuestions(run.RunId, state.Bookmarks.Select(b => b.ActivityInstanceId!))) ||
                        state.Bookmarks.Count == 1 && state.Bookmarks.Single().ActivityId == store.GateActivity(run))) continue;
                }
                store.Observe(run, "uncertain");
            }
            foreach (var run in store.LiveRecoveries())
            {
                var instance = await instances.FindAsync(new WorkflowInstanceFilter { Id = run.RunId }, stoppingToken);
                if (instance != null)
                {
                    var client = await runtime.CreateClientAsync(run.RunId);
                    var state = await client.ExportStateAsync(stoppingToken);
                    if (state.DefinitionVersionId == run.WorkflowVersion && state.SubStatus == WorkflowSubStatus.Finished &&
                        state.Output.TryGetValue("result", out var output) && output is string value)
                    {
                        store.Observe(run, "completed", value);
                        continue;
                    }
                }
                store.Observe(run, "interrupted");
            }
        }
        var slots = int.Parse(Environment.GetEnvironmentVariable("XIN_EXECUTION_SLOTS") ?? "1");
        if (slots is < 1 or > 8) throw new InvalidDataException("Execution slots must be between one and eight");
        Ready = true;
        await Task.WhenAll(Enumerable.Range(0, slots).Select(slot => Work(slot == 0, stoppingToken)));
    }

    private async Task Work(bool pollExternal, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (pollExternal && store.DueExternal() is { } external)
            {
                using var scope = scopes.CreateScope();
                var endpoint = scope.ServiceProvider.GetService<Delegation>();
                if (endpoint?.Revision != external.Revision) store.Observe(external.Run, "uncertain");
                else
                {
                    try { await endpoint.Poll(store, external.Run, external.Id, stoppingToken); }
                    catch (Exception e) when (!stoppingToken.IsCancellationRequested && e is HttpRequestException or InvalidOperationException or TaskCanceledException or InvalidDataException or System.Text.Json.JsonException or ApiError)
                    { log.LogWarning("Status unavailable for run {RunId}", external.Run.RunId); }
                }
            }
            var work = store.Next();
            if (work == null)
            {
                await store.WaitForWork(stoppingToken);
                continue;
            }
            var (run, prompt) = work.Value;
            using var trace = Observability.Source.StartActivity("workflow.dispatch", System.Diagnostics.ActivityKind.Internal, new ActivityContext(
                ActivityTraceId.CreateFromString(run.RunId), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded));
            trace?.SetTag("xin.run.id", run.RunId);
            ActiveRuns? active = null;
            try
            {
                active = new ActiveRuns(run.RunId, stoppingToken, run.State == "cancelling" ? null : store.RemainingAge(run));
                if (run.State != "cancelling" && store.IsCancelling(run.RunId)) continue;
                await DispatchAsync(run, prompt, active.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (OperationCanceledException) when (active?.Token.IsCancellationRequested == true) { continue; }
            catch (Exception ex)
            {
                log.LogError("Execution {RunId} could not be reconciled ({Category})", run.RunId, ex.GetType().Name);
                store.Observe(run, "uncertain");
            }
            finally
            {
                active?.Dispose();
                store.Release(run.RunId);
            }
        }
    }

    private async Task DispatchAsync(Run run, string prompt, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var runtime = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
        var instances = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var client = await runtime.CreateClientAsync(run.RunId);
        var instance = await instances.FindAsync(new WorkflowInstanceFilter { Id = run.RunId }, ct);
        if (run.State != "cancelling" && !store.PolicyCurrent(run))
        {
            store.Observe(run, "uncertain");
            return;
        }
        var input = new Dictionary<string, object> { ["prompt"] = prompt };
        if (instance == null)
        {
            if (run.State == "cancelling") { store.Observe(run, store.CancellationOutcome(run.RunId)); return; }
            if (run.State != "running" || store.HasAttempts(run.RunId) || store.LocalUncertain(run.RunId) || store.HasExternalIntent(run.RunId)) { store.Observe(run, "uncertain"); return; }
            await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
            {
                WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionVersionId(run.WorkflowVersion),
                Input = input
            }, ct);
        }
        var state = await client.ExportStateAsync(ct);
        if (state.DefinitionVersionId != run.WorkflowVersion)
        {
            store.Observe(run, "uncertain");
            return;
        }
        if (run.State == "cancelling" && state.SubStatus is not (WorkflowSubStatus.Finished or WorkflowSubStatus.Cancelled or WorkflowSubStatus.Faulted))
        {
            await client.CancelAsync(ct);
            state = await client.ExportStateAsync(ct);
        }
        if (state.SubStatus == WorkflowSubStatus.Pending && run.State == "running" && !store.HasAttempts(run.RunId) && !store.Ambiguous(run.RunId))
        {
            await client.RunInstanceIfPendingAsync(new RunWorkflowInstanceRequest { Input = input }, ct);
            state = await client.ExportStateAsync(ct);
        }
        if (WorkflowLibrary.DesignFor(run.WorkflowVersion) != null && run.State != "cancelling")
        {
            while (state.SubStatus == WorkflowSubStatus.Suspended && !store.IsCancelling(run.RunId))
            {
                var visits = state.Bookmarks.Select(b => b.ActivityInstanceId!).ToArray();
                if (!store.HaveQuestions(run.RunId, visits)) { store.Observe(run, "uncertain"); return; }
                var visit = store.ResolvedVisit(run.RunId, visits);
                if (visit == null) { store.WaitQuestions(run, visits); return; }
                await client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = state.Bookmarks.Single(b => b.ActivityInstanceId == visit).Id, Input = input }, ct);
                state = await client.ExportStateAsync(ct);
            }
            if (state.SubStatus == WorkflowSubStatus.Finished)
            {
                var failed = store.BlockValues(run.RunId).Keys.Any(k => k.StartsWith("failed."));
                store.Observe(run, failed ? (store.Ambiguous(run.RunId) ? "uncertain" : "failed") : "completed", failed ? null : state.Output.GetValueOrDefault("result")?.ToString());
                return;
            }
        }
        if (state.SubStatus == WorkflowSubStatus.Suspended && run.State != "cancelling")
        {
            if (run.State == "resuming")
            {
                var bookmark = state.Bookmarks.Single(b => b.ActivityId == store.GateActivity(run));
                if (store.GateKind(run) != "confirm") input["prompt"] = run.Workflow switch { "wait-event" => store.EventValue(run.RunId), "delegate" => store.DelegatedResult(run.RunId), _ => store.Response(run.RunId) };
                await client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = bookmark.Id, Input = input }, ct);
            }
            else if (store.GateActivity(run) != null && state.Bookmarks.Count == 1 && state.Bookmarks.Single().ActivityId == store.GateActivity(run))
            {
                store.Observe(run, "suspended");
                return;
            }
            state = await client.ExportStateAsync(ct);
        }
        switch (state.SubStatus)
        {
            case WorkflowSubStatus.Finished when state.Output.TryGetValue("result", out var result) && result is string value:
                store.Observe(run, "completed", value);
                break;
            case WorkflowSubStatus.Cancelled:
                store.Observe(run, store.CancellationOutcome(run.RunId));
                break;
            case WorkflowSubStatus.Interrupted:
                store.Observe(run, store.Ambiguous(run.RunId) ? "uncertain" : "interrupted");
                break;
            case WorkflowSubStatus.Faulted:
                store.Observe(run, store.HasOpenAttempt(run.RunId) || store.LocalUncertain(run.RunId) || store.HasExternalIntent(run.RunId) ? "uncertain" : "failed");
                break;
            default:
                store.Observe(run, "uncertain");
                break;
        }
    }
}
