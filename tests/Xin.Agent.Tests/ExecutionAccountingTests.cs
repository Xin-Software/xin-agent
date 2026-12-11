using Microsoft.Data.Sqlite;
using System.Text.Json;
using Xin.Agent.Core;
using Xin.Agent.Persistence.Sqlite;
using Xunit;

namespace Xin.Agent.Tests;

public sealed class ExecutionAccountingTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private string Path => System.IO.Path.Combine(directory.FullName, "records.db");
    public void Dispose() => directory.Delete(true);
    private static string Admit(RunStore store)
    {
        var run = store.Admit("owner", new("echo", "xin-echo-v1", "hello", "key", null, "key"));
        store.Next();
        return run.RunId;
    }
    private void DeleteEvidence()
    {
        using var db = new SqliteConnection($"Data Source={Path};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "DELETE FROM payloads; DELETE FROM journal; DELETE FROM visit_inputs; DELETE FROM block_visits; DELETE FROM model_prompts;";
        command.ExecuteNonQuery();
    }

    [Fact]
    public void ActivityChargesSurviveEvidenceDeletionAndChargeResumptions()
    {
        using var store = new RunStore(Path, new ExecutionLimits(Activities: 2));
        var run = Admit(store);
        store.RecordActivity(run, "activity", "same-occurrence", "activity.started");
        DeleteEvidence();
        store.RecordActivity(run, "activity", "same-occurrence", "activity.started");
        DeleteEvidence();
        Assert.Equal("activity_limit", Assert.Throws<InvalidOperationException>(() =>
            store.RecordActivity(run, "activity", "another-occurrence", "activity.started")).Message);
    }

    [Fact]
    public async Task ConcurrentFailedToolAdmissionsConsumeBudgetWithoutJournal()
    {
        using var store = new RunStore(Path, new ExecutionLimits(Tools: 3));
        var run = Admit(store);
        var admitted = 0;
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() =>
        {
            try
            {
                var call = store.BeginLocalCall(run, "fixture");
                Interlocked.Increment(ref admitted);
                store.EndLocalCall(run, call, false);
            }
            catch (InvalidOperationException e) when (e.Message == "tool_limit") { }
        })));
        Assert.Equal(3, admitted);
        DeleteEvidence();
        Assert.Equal("tool_limit", Assert.Throws<InvalidOperationException>(() => store.BeginLocalCall(run)).Message);
    }

    [Fact]
    public void SessionMutationReceiptDoesNotNeedVisitOrEvidenceAndSurvivesRestart()
    {
        string run;
        var variable = new WorkflowVariable("count", "session", JsonSerializer.SerializeToElement(new { type = "integer" }));
        using (var store = new RunStore(Path))
        {
            run = Admit(store);
            store.PutBlockValue(run, variable.Key, "0");
            Assert.Equal("1", store.AssignTypedVariable(run, "occurrence", variable, JsonSerializer.SerializeToElement(1), true));
            DeleteEvidence();
        }
        using var recovered = new RunStore(Path);
        Assert.Equal("1", recovered.AssignTypedVariable(run, "occurrence", variable, JsonSerializer.SerializeToElement(1), true));
        Assert.Equal("1", recovered.BlockValue(run, variable.Key));
    }

    [Fact]
    public void ServiceToolReceiptSurvivesEvidenceRemoval()
    {
        using var store = new RunStore(Path, new ExecutionLimits(Tools: 1));
        var run = Admit(store);
        Assert.Equal("xin-agent", store.ServiceName(run));
        DeleteEvidence();
        Assert.False(store.LocalUncertain(run));
        Assert.Equal("tool_limit", Assert.Throws<InvalidOperationException>(() => store.BeginLocalCall(run)).Message);
    }

    [Fact]
    public void ConcurrentModelCorrelationDoesNotRequirePrompts()
    {
        using var store = new RunStore(Path);
        var run = Admit(store);
        using var first = new OperationScope(run, "first", CancellationToken.None);
        store.Catalog.CurrentBlock.Value = (run, "agent-a", "first");
        var attempt = store.Accounting.Reserve(run, 10, 10);
        DeleteEvidence();
        using var second = new OperationScope(run, "second", CancellationToken.None);
        store.Catalog.CurrentBlock.Value = (run, "agent-b", "second");
        var other = store.Accounting.Reserve(run, 10, 10);
        Assert.True(store.OperationUncertain(run, "first"));
        Assert.False(store.OperationUncertain(run, "unrelated"));
        Assert.True(store.Settle(run, attempt, 1, 1));
        Assert.True(store.Settle(run, other, 1, 1));
    }
}
