using System.Text.Json;
using Xin.Agent.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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

namespace Xin.Agent.Workflows;

public sealed class Execution(IServiceScopeFactory scopes, IRunDispatch store, IBlockState blocks, IWorkflowInvocations calls, Catalog catalog, ActiveRunRegistry activeRuns, ILogger<Execution> log, ExecutionConcurrency concurrency,
    IEnumerable<IExecutionMaintenance> maintenance, IEnumerable<ResumeInput> inputs) : BackgroundService
{


    private readonly Dictionary<string, ResumeInput> resumeInputs = inputs.ToDictionary(i => i.Workflow);

    public bool Ready { get; private set; }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using (var startup = scopes.CreateScope())
        {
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
                    if (state.Bookmarks.Any(b => BackgroundBookmark(run, b)))
                    {
                        if (state.DefinitionVersionId == run.WorkflowVersion && store.PolicyCurrent(run) && MatchCalls(run, state.Bookmarks) &&
                            await PendingBackgroundReceipts(run, state.Bookmarks, startup.ServiceProvider, stoppingToken))
                        {
                            // Elsa owns the persisted completion delivery. Never replay the operation.
                            if (run.State != "suspended")
                                blocks.WaitQuestions(run, state.Bookmarks.Where(b => !BackgroundBookmark(run, b) && !ReceiptBookmark(run, b) && !SettlementBookmark(run, b) && !OperationBookmark(run, b)).Select(b => b.ActivityInstanceId!));
                            await startup.ServiceProvider.GetRequiredService<IBookmarkQueueSignaler>().TriggerAsync(stoppingToken);
                        }
                        else store.Observe(run, store.Ambiguous(run.RunId) ? "uncertain" : "interrupted");
                        continue;
                    }
                    if (MatchCalls(run, state.Bookmarks) && store.PolicyCurrent(run) && state.SubStatus == WorkflowSubStatus.Suspended && state.DefinitionVersionId == run.WorkflowVersion &&
                        state.Bookmarks.Count > 0 && KnownBookmarks(run, state.Bookmarks))
                    {
                        if (SettlementReady(run, state.Bookmarks) || state.Bookmarks.Any(b => OperationReady(run, b) || ReceiptReady(run, b))) store.Observe(run, "resuming");
                        continue;
                    }
                }
                store.Observe(run, "uncertain");
            }
            foreach (var run in store.RunningRecoveries())
            {
                var instance = await instances.FindAsync(new WorkflowInstanceFilter { Id = run.RunId }, stoppingToken);
                if (instance != null)
                {
                    var client = await runtime.CreateClientAsync(run.RunId);
                    var state = await client.ExportStateAsync(stoppingToken);
                    if (state.Bookmarks.Any(b => BackgroundBookmark(run, b)))
                    {
                        if (state.DefinitionVersionId == run.WorkflowVersion && store.PolicyCurrent(run) && MatchCalls(run, state.Bookmarks) &&
                            await PendingBackgroundReceipts(run, state.Bookmarks, startup.ServiceProvider, stoppingToken))
                        {
                            // Elsa owns the persisted completion delivery. Never replay the operation.
                            if (run.State != "suspended")
                                blocks.WaitQuestions(run, state.Bookmarks.Where(b => !BackgroundBookmark(run, b) && !ReceiptBookmark(run, b) && !SettlementBookmark(run, b) && !OperationBookmark(run, b)).Select(b => b.ActivityInstanceId!));
                            await startup.ServiceProvider.GetRequiredService<IBookmarkQueueSignaler>().TriggerAsync(stoppingToken);
                        }
                        else store.Observe(run, store.Ambiguous(run.RunId) ? "uncertain" : "interrupted");
                        continue;
                    }
                    if (!MatchCalls(run, state.Bookmarks)) { store.Observe(run, "uncertain"); continue; }
                    var visits = state.Bookmarks.Select(b => b.ActivityInstanceId!).ToArray();
                    if (store.PolicyCurrent(run) && state.DefinitionVersionId == run.WorkflowVersion && state.SubStatus == WorkflowSubStatus.Suspended &&
                        visits.Length > 0 && !store.Ambiguous(run.RunId) && KnownBookmarks(run, state.Bookmarks))
                    {
                        if (SettlementReady(run, state.Bookmarks) || state.Bookmarks.Any(b => OperationReady(run, b) || ReceiptReady(run, b))) store.Observe(run, "resuming");
                        else blocks.WaitQuestions(run, state.Bookmarks.Where(b => !SettlementBookmark(run, b) && !OperationBookmark(run, b) && !BackgroundBookmark(run, b) && !ReceiptBookmark(run, b)).Select(b => b.ActivityInstanceId!));
                        continue;
                    }
                    if (store.PolicyCurrent(run) && state.DefinitionVersionId == run.WorkflowVersion && state.SubStatus == WorkflowSubStatus.Finished &&
                        state.Output.TryGetValue("operation", out var terminal))
                    {
                        var operation = JsonSerializer.Deserialize<OperationalValue<JsonElement>>(terminal is JsonElement text ? text.GetString()! : (string)terminal!, WorkflowDesign.Json);
                        store.Observe(run, store.Ambiguous(run.RunId) ? "uncertain" : operation is OperationalCancelled ? "cancelled" : "failed");
                        continue;
                    }
                    if (store.PolicyCurrent(run) && !store.Ambiguous(run.RunId) && run.SessionId == null &&
                        state.DefinitionVersionId == run.WorkflowVersion && state.SubStatus == WorkflowSubStatus.Finished &&
                        state.Output.TryGetValue("result", out var output) && WireResult(run, output) is { } value)
                    {
                        store.Observe(run, "completed", value);
                        continue;
                    }
                }
                store.Observe(run, store.Ambiguous(run.RunId) ? "uncertain" : "interrupted");
            }
        }
        var slots = concurrency.Slots;
        Ready = true;
        await Task.WhenAll(Enumerable.Range(0, slots).Select(slot => Work(slot == 0, stoppingToken)));
    }

    private async Task<bool> PendingBackgroundReceipts(Run run, IEnumerable<Bookmark> bookmarks, IServiceProvider services, CancellationToken ct)
    {
        var queue = services.GetRequiredService<IBookmarkQueueStore>();
        foreach (var bookmark in bookmarks.Where(b => BackgroundBookmark(run, b)))
            if (await queue.FindAsync(new Elsa.Workflows.Runtime.Filters.BookmarkQueueFilter
            { WorkflowInstanceId = run.RunId, BookmarkId = bookmark.Id }, ct) == null) return false;
        return true;
    }

    private static string WireResult(Run run, object? output) => System.Text.Json.JsonSerializer.Serialize(output);

    private bool SettlementBookmark(Run run, Bookmark bookmark) => bookmark.Name == WorkflowCancellation.SettlementBookmark &&
        catalog.DesignFor(run.WorkflowVersion)?.Rows.Any(row => row.Id == bookmark.ActivityId && row.Kind == "Wait for settlement") == true;

    private bool OperationBookmark(Run run, Bookmark bookmark) => bookmark.Name == WorkflowCancellation.OperationBookmark &&
        catalog.DesignFor(run.WorkflowVersion)?.Rows.Any(row => row.Id == bookmark.ActivityId && row.CancellationSources is { Length: > 0 }) == true;

    private bool OperationReady(Run run, Bookmark bookmark)
    {
        if (!OperationBookmark(run, bookmark)) return false;
        var payload = JsonSerializer.SerializeToElement(bookmark.Payload);
        if (!payload.TryGetProperty("visits", out var occurrences)) return false;
        var visits = occurrences.Deserialize<string[]>()!;
        return visits.Length is > 0 and <= 256 && !visits.Any(visit => store.OperationUncertain(run.RunId, visit));
    }

    private bool BackgroundBookmark(Run run, Bookmark bookmark) => bookmark.Name == "BackgroundActivity" &&
        catalog.DesignFor(run.WorkflowVersion)?.Rows.Any(row => row.Id + "__operation" == bookmark.ActivityId && row.CancellationSources is { Length: > 0 }) == true;

    private ResumeInput? ReceiptSource(Run run, Bookmark bookmark) => bookmark.Name == ReceiptWait.BookmarkName
        ? resumeInputs.Values.SingleOrDefault(source => catalog.DesignFor(run.WorkflowVersion)?.Rows.Any(row => row.Id == bookmark.ActivityId && row.Kind == source.ActivityKind) == true)
        : null;

    private bool ReceiptBookmark(Run run, Bookmark bookmark) => ReceiptSource(run, bookmark) != null;
    private bool ReceiptReady(Run run, Bookmark bookmark) => ReceiptSource(run, bookmark)?.Ready(run.RunId) == true;

    private bool KnownBookmarks(Run run, IEnumerable<Bookmark> bookmarks) =>
        blocks.HaveQuestions(run.RunId, bookmarks.Where(b => !SettlementBookmark(run, b) && !OperationBookmark(run, b) && !BackgroundBookmark(run, b) && !ReceiptBookmark(run, b)).Select(b => b.ActivityInstanceId!));

    private bool SettlementReady(Run run, IEnumerable<Bookmark> bookmarks) => bookmarks.Any() && bookmarks.All(b => SettlementBookmark(run, b)) &&
        !calls.HasUnsettledChildren(run.RunId) && !store.Ambiguous(run.RunId);

    private bool MatchCalls(Run run, IEnumerable<Bookmark> bookmarks) =>
        bookmarks.All(b => calls.MatchesBookmark(run.RunId, b.ActivityInstanceId!, b.Id));

    private async Task Work(bool pollExternal, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (pollExternal)
                foreach (var task in maintenance) await task.PollAsync(stoppingToken);
            var work = store.Next();
            if (work == null)
            {
                await store.WaitForWork(stoppingToken);
                continue;
            }
            var (run, prompt) = work.Value;
            var origin = store.TraceParent(run.RunId);
            using var trace = Observability.Source.StartActivity("workflow.dispatch", System.Diagnostics.ActivityKind.Internal, new ActivityContext(
                ActivityTraceId.CreateFromString(origin.Root), origin.Span == null ? ActivitySpanId.CreateRandom() : ActivitySpanId.CreateFromString(origin.Span), ActivityTraceFlags.Recorded));
            trace?.SetTag("xin.run.id", run.RunId);
            ActiveRunRegistry.Lease? active = null;
            try
            {
                active = activeRuns.Register(run.RunId, stoppingToken, run.State == "cancelling" ? null : store.RemainingAge(run), interruptible: run.State != "cancelling");
                if (run.State != "cancelling" && store.IsCancelling(run.RunId)) continue;
                await DispatchAsync(run, prompt, origin, active.Token);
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

    private async Task DispatchAsync(Run run, string prompt, InvocationOrigin origin, CancellationToken ct)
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
            if (run.State != "running" || calls.HasCalls(run.RunId) || store.HasAttempts(run.RunId) || store.LocalUncertain(run.RunId) || store.HasExternalIntent(run.RunId)) { store.Observe(run, "uncertain"); return; }
            await scope.ServiceProvider.GetRequiredService<WorkflowLibrary>().EnsureImported(run.WorkflowVersion, ct);
            await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
            {
                WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionVersionId(run.WorkflowVersion),
                ParentId = origin.Parent,
                SchedulingWorkflowInstanceId = origin.Parent,
                SchedulingActivityExecutionId = origin.Visit,
                SchedulingCallStackDepth = origin.Depth,
                Input = input
            }, ct);
        }
        var state = await client.ExportStateAsync(ct);
        if (state.DefinitionVersionId != run.WorkflowVersion || !MatchCalls(run, state.Bookmarks))
        {
            store.Observe(run, "uncertain");
            return;
        }
        if (run.State == "cancelling" && state.SubStatus is not (WorkflowSubStatus.Finished or WorkflowSubStatus.Cancelled or WorkflowSubStatus.Faulted))
        {
            await client.CancelAsync(ct);
            state = await client.ExportStateAsync(ct);
        }
        if (state.SubStatus == WorkflowSubStatus.Pending && run.State == "running" && !calls.HasCalls(run.RunId) && !store.HasAttempts(run.RunId) && !store.Ambiguous(run.RunId))
        {
            await client.RunInstanceIfPendingAsync(new RunWorkflowInstanceRequest { Input = input }, ct);
            state = await client.ExportStateAsync(ct);
        }
        if (run.State != "cancelling")
        {
            while (state.SubStatus == WorkflowSubStatus.Suspended && !store.IsCancelling(run.RunId))
            {
                var visits = state.Bookmarks.Select(b => b.ActivityInstanceId!).ToArray();
                if (!MatchCalls(run, state.Bookmarks) || !KnownBookmarks(run, state.Bookmarks)) { store.Observe(run, "uncertain"); return; }
                var ordinary = state.Bookmarks.Where(b => !SettlementBookmark(run, b) && !OperationBookmark(run, b) && !BackgroundBookmark(run, b) && !ReceiptBookmark(run, b)).Select(b => b.ActivityInstanceId!).ToArray();
                var visit = blocks.ResolvedVisit(run.RunId, ordinary);
                if (visit == null) visit = state.Bookmarks.FirstOrDefault(b => OperationReady(run, b) || ReceiptReady(run, b))?.ActivityInstanceId;
                if (visit == null && SettlementReady(run, state.Bookmarks)) visit = state.Bookmarks.First().ActivityInstanceId;
                if (visit == null)
                {
                    if (state.Bookmarks.Any(b => SettlementBookmark(run, b) || OperationBookmark(run, b)) && store.Ambiguous(run.RunId)) { store.Observe(run, "uncertain"); return; }
                    blocks.WaitQuestions(run, ordinary);
                    return;
                }
                await client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = state.Bookmarks.Single(b => b.ActivityInstanceId == visit).Id, Input = input }, ct);
                state = await client.ExportStateAsync(ct);
            }
            if (state.SubStatus == WorkflowSubStatus.Finished)
            {
                if (state.Output.TryGetValue("operation", out var terminal))
                {
                    var operation = JsonSerializer.Deserialize<OperationalValue<JsonElement>>(terminal is JsonElement text ? text.GetString()! : (string)terminal!, WorkflowDesign.Json);
                    store.Observe(run, store.Ambiguous(run.RunId) ? "uncertain" : operation is OperationalCancelled ? "cancelled" : "failed");
                    return;
                }
                var failed = blocks.BlockValues(run.RunId).Keys.Any(k => k.StartsWith("failed."));
                if (catalog.UsesTypedData(run.WorkflowVersion) && !state.Output.ContainsKey("result")) failed = true;
                store.Observe(run, failed ? (store.Ambiguous(run.RunId) ? "uncertain" : "failed") : "completed", failed || !state.Output.TryGetValue("result", out var resultValue) ? null : WireResult(run, resultValue));
                return;
            }
        }
        switch (state.SubStatus)
        {
            case WorkflowSubStatus.Finished when state.Output.TryGetValue("result", out var result) && WireResult(run, result) is { } value:
                store.Observe(run, "completed", value);
                break;
            case WorkflowSubStatus.Cancelled:
                store.Observe(run, store.CancellationOutcome(run.RunId));
                break;
            case WorkflowSubStatus.Interrupted:
                store.Observe(run, store.Ambiguous(run.RunId) ? "uncertain" : "interrupted");
                break;
            case WorkflowSubStatus.Faulted:
                store.Observe(run, store.Ambiguous(run.RunId) ? "uncertain" : "failed");
                break;
            default:
                store.Observe(run, "uncertain");
                break;
        }
    }
}
