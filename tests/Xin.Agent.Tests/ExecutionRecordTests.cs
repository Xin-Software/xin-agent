using System.Text.Json;
using Xin.Agent.Core;
using Xin.Agent.Persistence.Sqlite;
using Xunit;

namespace Xin.Agent.Tests;

public sealed class ExecutionRecordTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    public void Dispose() => directory.Delete(true);
    private RunStore Store(bool capture = true) => new(Path.Combine(directory.FullName, "records.db"), captureEvidence: capture);
    private static string Admit(RunStore store, string key = "key")
    {
        var run = store.Admit("owner", new("echo", "xin-echo-v1", "hello", key, null, key));
        store.Next();
        return run.RunId;
    }

    [Fact]
    public void ResumeUpdatesOneOccurrenceWithoutClaimingSuccessfulSubstantiveExecution()
    {
        using var store = Store();
        var run = Admit(store);
        store.RecordActivity(run, "activity", "occurrence", "activity.started");
        store.RecordActivity(run, "activity", "occurrence", "activity.waiting", 2);
        store.RecordActivity(run, "activity", "occurrence", "activity.started");
        store.BlockEvent(run, "activity", "occurrence", "operation.propagated_failure", new { value = new { code = "original", message = "Safe", evidence = new { visitId = "origin" } } });
        store.BlockEvent(run, "activity", "occurrence", "block.routed", new { exit = "operational" });
        store.RecordActivity(run, "activity", "occurrence", "activity.operational_failure", 3);
        var record = Assert.Single(store.Occurrences("owner", run).Items);
        Assert.Equal("completed", record.Status);
        Assert.Equal("failure", record.ResultCase);
        Assert.Equal("propagated", record.Behavior);
        Assert.Equal(2, record.Activations);
        Assert.Equal(5, record.ObservedDurationMs);
        Assert.Equal(["operational"], record.Outcomes);
        Assert.NotNull(record.CompletedAt);
        Assert.Equal("origin", record.Provenance!.Value.GetProperty("origin").GetProperty("value").GetProperty("evidence").GetProperty("visitId").GetString());
    }

    [Fact]
    public void OccurrenceQueriesAreBoundedAndOwnerScoped()
    {
        using var store = Store();
        var run = Admit(store);
        for (var i = 0; i < 4; i++) store.RecordActivity(run, "activity", "visit-" + i, "activity.started");
        var page = store.Occurrences("owner", run, limit: 2);
        Assert.Equal(2, page.Items.Count);
        var last = store.Occurrences("owner", run, page.NextCursor, 2);
        Assert.Null(last.NextCursor);
        Assert.Equal(4, page.Items.Concat(last.Items).Select(x => x.Id).Distinct().Count());
        Assert.Throws<ApiError>(() => store.Occurrences("stranger", run));
        Assert.Throws<ApiError>(() => store.Occurrence("stranger", run, "visit-0"));
        Assert.Throws<ApiError>(() => store.Occurrences("owner", run, "unrelated"));
        Assert.Throws<ApiError>(() => store.Occurrences("owner", run, limit: 101));
    }

    [Fact]
    public void DispatchedOperationIsUnsettledUntilItsOutcomeIsKnown()
    {
        using var store = Store(false);
        var run = Admit(store);
        var call = store.BeginLocalCall(run, "fixture");
        store.LocalIntent(run, call);
        var active = Assert.Single(store.ToolInvocations("owner", run).Items);
        Assert.True(active.Dispatched);
        Assert.False(active.Settled);
        Assert.False(active.Uncertain);
        store.EndLocalCall(run, call, false);
        var uncertain = Assert.Single(store.ToolInvocations("owner", run).Items);
        Assert.True(uncertain.Uncertain);
        Assert.Null(uncertain.SettledAt);
        Assert.False(uncertain.Settled);
    }

    [Fact]
    public void EvidenceDistinguishesNullMissingRedactionAndDisabledCapture()
    {
        using (var store = Store())
        {
            var run = Admit(store);
            store.RecordActivity(run, "activity", "occurrence", "activity.started");
            store.VisitOutput("occurrence", "null");
            var value = store.EvidenceValue("owner", run, "occurrence", "output", "result");
            Assert.Equal("available", value.Availability);
            Assert.Equal(JsonValueKind.Null, value.Value!.Value.ValueKind);
            Assert.Equal("unavailable", store.EvidenceValue("owner", run, "occurrence", "input", "input").Availability);
            store.Catalog.Secrets.Register("private-key");
            store.VisitInput("occurrence", "input", "\"private-key\"");
            Assert.Equal("redacted", store.EvidenceValue("owner", run, "occurrence", "input", "input").Availability);
        }
        using var without = Store(false);
        var next = Admit(without, "other");
        without.RecordActivity(next, "activity", "other", "activity.started");
        without.VisitOutput("other", "false");
        Assert.Equal("notCaptured", without.EvidenceValue("owner", next, "other", "output", "result").Availability);
        Assert.Null(without.EvidenceValue("owner", next, "other", "output", "result").Value);
        Assert.Throws<ApiError>(() => without.ExpireEvidence("owner", next));
    }
}
