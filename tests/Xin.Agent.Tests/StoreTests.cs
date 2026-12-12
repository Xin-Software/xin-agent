using Xin.Agent.Core;
using Xin.Agent.Persistence.Sqlite;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Xin.Agent.Tests;

public sealed class StoreTests : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory();
    private readonly RunStore store;
    public StoreTests() => store = new RunStore(Path.Combine(dir.FullName, "store.db"));
    public void Dispose()
    {
        store.Dispose();
        dir.Delete(true);
    }

    private Run Admit(string key = "test") => store.Admit("owner", new Submission("echo", "xin-echo-v1", "hello", key, null, key));

    [Fact]
    public void RepeatedToolApprovalsBelongToDistinctOperationsOfOneOccurrence()
    {
        var run = Admit();
        run = store.Next()!.Value.Run;
        var schema = JsonSerializer.Deserialize<JsonElement>("{\"type\":\"object\"}");
        var tool = new Resource("tool", "approved", 1, "v1", "")
        {
            Capabilities = new ToolDescriptor("approved", "v1", "test", "test", schema, schema, "none", "none", "none", 10, true)
        };
        store.Catalog.AddResource(tool);
        var arguments = JsonSerializer.Deserialize<JsonElement>("{}");
        store.Catalog.CurrentBlock.Value = (run.RunId, "agent", "visit");
        try
        {
            for (var index = 0; index < 2; index++)
            {
                var question = "operation-" + index;
                store.StageToolApproval(run.RunId, "visit", "agent", tool, arguments, question);
                store.WaitQuestions(store.Get("owner", run.RunId), ["visit"]);
                Assert.Equal(question, Assert.Single(store.Interactions("owner"), i => i.State == "pending").InteractionId);
                store.Respond("owner", "owner", question, "approve", 1, "answer-" + index);
                Assert.Equal("visit", store.ResolvedVisit(run.RunId, ["visit"]));
                using var operation = new OperationScope(run.RunId, "visit", CancellationToken.None);
                var call = store.BeginLocalCall(run.RunId, "approved");
                using (new ToolInvocationScope(index == 1 ? "operation-0" : "unrelated"))
                    Assert.Throws<InvalidOperationException>(() => store.ConsumeToolApproval(run.RunId, call, tool, arguments));
                using (new ToolInvocationScope(question)) store.ConsumeToolApproval(run.RunId, call, tool, arguments);
                store.EndLocalCall(run.RunId, call, true);
                Assert.Null(store.ResolvedVisit(run.RunId, ["visit"]));
            }
            Assert.Equal(2, store.Interactions("owner").Count);
        }
        finally { store.Catalog.CurrentBlock.Value = null; }
    }

    [Fact]
    public void SuspendedWorkRequiresAnOperationCapabilityAndStillEnforcesBudget()
    {
        var run = Admit();
        run = store.Next()!.Value.Run;
        store.Observe(run, "suspended");
        Assert.Throws<InvalidOperationException>(() => store.Reserve(run.RunId, 2, 2));
        Assert.Throws<InvalidOperationException>(() => store.BeginLocalCall(run.RunId));
        using (new OperationScope(run.RunId, "visit", CancellationToken.None))
        {
            var attempt = store.Reserve(run.RunId, 2, 2);
            Assert.Throws<InvalidOperationException>(() => store.Reserve(run.RunId, 2, 2));
            Assert.True(store.Accounting.Settle(run.RunId, attempt, 1, 1));
            var call = store.BeginLocalCall(run.RunId);
            store.EndLocalCall(run.RunId, call, true);
        }
        Assert.Throws<InvalidOperationException>(() => store.BeginLocalCall(run.RunId));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using (new OperationScope(run.RunId, "visit", cancelled.Token))
            Assert.Throws<InvalidOperationException>(() => store.BeginLocalCall(run.RunId));
    }

    [Fact]
    public void CancellationSignalsOperationsButDoesNotInterruptCancellationReconciliation()
    {
        var registry = new ActiveRunRegistry();
        using var reconciliation = registry.Register("run", CancellationToken.None, null, interruptible: false);
        using var operation = registry.RegisterOperation("run", "operation", CancellationToken.None);
        registry.Signal("run");
        Assert.True(operation.Token.IsCancellationRequested);
        Assert.False(reconciliation.Token.IsCancellationRequested);
    }

    [Fact]
    public void ModelPromptsPreserveTextAndEnforceRunOwnership()
    {
        var run = Admit().RunId;
        store.Next();
        store.Catalog.Secrets.Register("private-key");
        store.Catalog.Secrets.Register("key-with-\"-quote");
        const string prompt = "\nRead <example> & respond.\n  Keep whitespace.";
        var attempt = store.Accounting.Reserve(run, 50, 15, 100, [new("system", "Use private-key"), new("user", prompt),
            new("tool", "Tool result", JsonSerializer.SerializeToElement(new { result = "key-with-\"-quote" }))]);
        var parts = JsonSerializer.SerializeToElement(store.ModelEvidence("owner", run, attempt, "request").Value);
        Assert.Equal("Use [redacted]", parts[0].GetProperty("text").GetString());
        Assert.Equal(prompt, parts[1].GetProperty("text").GetString());
        Assert.Equal("[redacted]", parts[2].GetProperty("data").GetProperty("result").GetString());
        Assert.Throws<ApiError>(() => store.ModelEvidence("other", run, attempt, "request"));
        Assert.Throws<ApiError>(() => store.ModelInvocations("other", run));
        Assert.Throws<ApiError>(() => store.ModelEvidence("owner", Admit("other").RunId, attempt, "request"));
        Assert.DoesNotContain("example", JsonSerializer.Serialize(store.ModelInvocations("owner", run)));
    }

    [Fact]
    public void PublishRollsBackHistoryWhenDraftRevisionChanged()
    {
        var definitions = store.Definitions;
        var design = JsonSerializer.SerializeToElement(new { name = "test" });
        var stale = definitions.SaveDraft("demo", 0, null, design);
        var latest = definitions.SaveDraft("demo", stale.Revision, null, design);
        var file = new DefinitionFile("demo", "v1", "{}", "demo.json");
        Assert.Throws<ApiError>(() => definitions.PublishDraft(file, stale));
        Assert.Empty(definitions.Files());
        Assert.Empty(definitions.HistoryVersions("demo"));
        Assert.Equal(latest.Revision, definitions.Draft("demo")!.Revision);
        Assert.Equal(file.Version, definitions.PublishDraft(file, latest).Basis);
        Assert.Equal(new WorkflowFileReference(file.Id, file.Version, file.Path), Assert.Single(definitions.Files()));
        Assert.Equal(file.Body, definitions.RevisionBody(file.Version));
    }

    [Fact]
    public void CallableRevisionIndexIncludesInactiveAndPreviewContracts()
    {
        var definitions = store.Definitions;
        const string body = """{"customProperties":{"xinCallable":{}}}""";
        definitions.RecordDefinition(new("demo", "v1", body, "demo.json"), true);
        definitions.RecordDefinition(new("demo", "v2", "{}", "demo.json"), true);
        definitions.RecordDefinition(new("demo", "preview", body, "demo.json"), false);
        Assert.Equal(new[] { "preview", "v1" }, definitions.CallableRevisions().Order());
        Assert.True(definitions.IsPublished("demo", "v1"));
        Assert.False(definitions.IsPublished("demo", "preview"));
    }

    [Fact]
    public async Task ConcurrentAttemptsNeverReserveTheSameRemainingCapacity()
    {
        var id = Admit().RunId;
        store.Next();
        var calls = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() =>
        {
            try
            {
                var key = store.Reserve(id, 16384, 256);
                Assert.True(store.Settle(id, key, 16, 4, 3, 2));
                return 1;
            }
            catch (InvalidOperationException) { return 0; }
        })));
        Assert.InRange(calls.Sum(), 1, 4);
        var usage = store.GetUsage("owner", id);
        Assert.Equal(calls.Sum(), usage.Calls);
        Assert.Equal(usage.Calls * 256, usage.ReservedOutput);
        Assert.Equal(usage.Calls * 3, usage.ReportedCachedInput);
        Assert.Equal(usage.Calls * 2, usage.ReportedReasoning);
    }

    [Fact]
    public void SettlementRetriesKeepOneReceipt()
    {
        var run = Admit();
        store.Next();
        var attempt = store.Reserve(run.RunId, 20, 10);
        Assert.True(store.Settle(run.RunId, attempt, 12, 3));
        Assert.True(store.Settle(run.RunId, attempt, 12, 3));
        Assert.Throws<InvalidOperationException>(() => store.Settle(run.RunId, attempt, 11, 3));
        Assert.Equal("settled", Assert.Single(store.ModelInvocations("owner", run.RunId).Items).Status);
        Assert.Equal(12, store.GetUsage("owner", run.RunId).ReportedInput);
    }

    [Fact]
    public void OvershootBlocksSubsequentProviderAttempts()
    {
        var id = Admit().RunId;
        store.Next();
        var attempt = store.Reserve(id, 50, 15);
        Assert.False(store.Settle(id, attempt, 51, 14));
        Assert.Throws<InvalidOperationException>(() => store.Reserve(id, 50, 15));
        Assert.Equal(1, store.GetUsage("owner", id).Unsettled);
    }

    [Fact]
    public void IdenticalPayloadStillResolvesAfterDefaultChanges()
    {
        store.SetDefault("owner", "echo");
        using var doc = JsonDocument.Parse("""{"input":{"prompt":"test"},"idempotencyKey":"abc"}""");
        Submission Parse() => Submission.Parse(doc.RootElement, null, null, store, "owner");
        var run = store.Admit("owner", Parse());
        store.SetDefault("owner", "confirm");
        Assert.Equal(run.RunId, store.Admit("owner", Parse()).RunId);
        Assert.Throws<ApiError>(() => store.Get("another", run.RunId));
    }

    [Fact]
    public void RecordPaginationPreservesOccurrencesWithoutEventReplay()
    {
        var id = Admit().RunId;
        for (var i = 0; i < 140; i++) store.RecordActivity(id, "activity", i.ToString(), "activity.completed");
        var first = store.Occurrences("owner", id, limit: 100);
        Assert.Equal(100, first.Items.Count);
        Assert.Equal(40, store.Occurrences("owner", id, first.NextCursor, 100).Items.Count);
        Assert.True(store.RecordChange("owner", id).Revision >= 140);
    }

    [Fact]
    public void DecisionAndCancelHaveOneWinner()
    {
        var id = Admit().RunId;
        var run = store.Next()!.Value.Run;
        store.StageQuestion(id, "question", "confirm", "Confirmation", "Confirm", "Approve?", ["approve", "reject"]);
        store.WaitQuestions(run, ["question"]);
        var i = store.Interactions("owner").Single();
        store.Cancel("owner", id);
        Assert.Throws<ApiError>(() => store.Respond("owner", "owner", i.InteractionId, "approve", 1, "decision"));
        Assert.Equal("cancelled", store.Interactions("owner").Single().State);
    }

    [Fact]
    public void FailingRecordUpdateRollsBackAdmission()
    {
        using var connection = new SqliteConnection("Data Source=" + Path.Combine(dir.FullName, "store.db"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER record_fault BEFORE UPDATE OF record_revision ON runs BEGIN SELECT RAISE(ABORT,'fault'); END;";
        command.ExecuteNonQuery();
        Assert.Throws<SqliteException>(() => Admit());
        Assert.Empty(store.List("owner"));
        command.CommandText = "DROP TRIGGER record_fault";
        command.ExecuteNonQuery();
        Assert.Equal("queued", Admit().State);
    }

    [Fact]
    public void FullDatabasePreservesEarlierAdmissionsAndRejectsPartialWrites()
    {
        using var bounded = new RunStore(Path.Combine(dir.FullName, "bounded.db"), databaseMiB: 1);
        var payload = new string('x', 8192);
        Run? first = null;
        var admitted = 0;
        for (; admitted < 256; admitted++)
        {
            var key = $"request-{admitted}";
            var input = new Submission("echo", "xin-echo-v1", payload, key, null, key);
            try
            {
                var run = bounded.Admit("owner", input);
                first ??= run;
            }
            catch (SqliteException error) when (error.SqliteErrorCode == 13)
            {
                Assert.Null(bounded.Prior("owner", key, key));
                break;
            }
        }
        Assert.InRange(admitted, 1, 255);
        Assert.Equal(first!.RunId, bounded.Prior("owner", "request-0", "request-0")!.RunId);
        Assert.Equal("queued", bounded.Execution("owner", first.RunId).Status);
    }

    [Fact]
    public void QueuedAdmissionReopensBeforeAnyAcknowledgmentOrDispatch()
    {
        var path = Path.Combine(dir.FullName, "crash.db");
        var submitted = new Submission("echo", "xin-echo-v1", "safe", "retry", null, "fingerprint");
        Run initial;
        using (var first = new RunStore(path)) initial = first.Admit("runner", submitted);
        using var recovered = new RunStore(path);
        Assert.Equal(initial.RunId, recovered.Admit("runner", submitted).RunId);
        Assert.Equal(initial.RunId, recovered.Next()!.Value.Run.RunId);
        Assert.Null(recovered.Next());
    }

    [Fact]
    public void ObsoleteDevelopmentDatabaseRequiresExplicitReset()
    {
        var path = Path.Combine(dir.FullName, "old.db");
        using (var old = new SqliteConnection("Data Source=" + path))
        {
            old.Open();
            using var command = old.CreateCommand();
            command.CommandText = """
                CREATE TABLE runs(id TEXT PRIMARY KEY,owner TEXT,key TEXT,workflow TEXT,version TEXT,prompt TEXT,state TEXT,created TEXT,result TEXT,UNIQUE(owner,key));
                CREATE TABLE journal(run TEXT,seq INTEGER,occurred TEXT,type TEXT,PRIMARY KEY(run,seq));
                CREATE TABLE interactions(id TEXT PRIMARY KEY,run TEXT UNIQUE,revision INTEGER,state TEXT,expires TEXT,response TEXT,key TEXT,actor TEXT);
                INSERT INTO runs VALUES('prior','runner','key','echo','xin-echo-v1','hello','completed','2026-01-01','hello');
                INSERT INTO journal VALUES('prior',1,'2026-01-01','execution.completed');
                PRAGMA user_version=1;
                """;
            command.ExecuteNonQuery();
        }
        var error = Assert.Throws<InvalidDataException>(() => new RunStore(path));
        Assert.Contains("Reset Xin state", error.Message);
    }

    [Fact]
    public void DuplicateLocalCallsShareOneToolBudget()
    {
        using var db = new RunStore(Path.Combine(dir.FullName, "limit.db"), new ExecutionLimits(Tools: 1));
        var run = db.Admit("owner", new Submission("echo", "xin-echo-v1", "x", "key", null, "fp"));
        db.Next();
        var call = db.BeginLocalCall(run.RunId);
        db.EndLocalCall(run.RunId, call, true);
        Assert.Throws<InvalidOperationException>(() => db.BeginLocalCall(run.RunId));
        Assert.Throws<InvalidOperationException>(() => db.ServiceName(run.RunId));
    }

    [Fact]
    public void DecisionExpiryIsCheckedBeforeTheWorkerSweep()
    {
        var id = Admit().RunId;
        store.StageQuestion(id, "question", "confirm", "Confirmation", "Confirm", "Approve?", ["approve", "reject"]);
        store.WaitQuestions(store.Next()!.Value.Run, ["question"]);
        using var connection = new SqliteConnection("Data Source=" + Path.Combine(dir.FullName, "store.db"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE block_questions SET expires='2000-01-01T00:00:00.0000000+00:00'";
        command.ExecuteNonQuery();
        var i = store.Interactions("owner").Single();
        Assert.Throws<ApiError>(() => store.Respond("owner", "owner", i.InteractionId, "approve", 1, "late"));
        store.Release(id);
        Assert.Equal("cancelling", store.Next()!.Value.Run.State);
        Assert.Equal("expired", store.Interactions("owner").Single().State);
    }

    [Fact]
    public void HostsKeepResourcesAndRedactionIsolated()
    {
        using var other = new RunStore(Path.Combine(dir.FullName, "other.db"));
        store.Catalog.AddResource(new("test", "private", 1, "v1", ""));
        store.Catalog.Secrets.Register("first-host-secret");
        Assert.Empty(other.Catalog.Resources);
        using var doc = JsonDocument.Parse("""{"workflow":"echo","input":{"prompt":"first-host-secret"},"idempotencyKey":"k"}""");
        Assert.Throws<ApiError>(() => Submission.Parse(doc.RootElement, null, null, store, "same"));
        Assert.Equal("first-host-secret", Submission.Parse(doc.RootElement, null, null, other, "same").Prompt);
    }

    [Fact]
    public void TerminalRecordFaultRollsBackCheckpointAndRevision()
    {
        var session = store.CreateSession("owner", "echo");
        var admitted = store.Admit("owner", new("echo", session.WorkflowVersion!, "hello", "key", session.SessionId, "fp"));
        var run = store.Next()!.Value.Run;
        store.StageCheckpoint(run.RunId, "agent", "binding", "saved");
        using var connection = new SqliteConnection("Data Source=" + Path.Combine(dir.FullName, "store.db"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER terminal_fault BEFORE UPDATE OF record_revision ON runs WHEN NEW.state='completed' BEGIN SELECT RAISE(ABORT,'fault'); END;";
        command.ExecuteNonQuery();
        Assert.Throws<SqliteException>(() => store.Observe(run, "completed", "hello"));
        Assert.Equal(0, store.Session("owner", session.SessionId).Revision);
        Assert.Equal("saved", store.Checkpoint(admitted.RunId, "agent", "binding")); // Still staged, not committed.
        command.CommandText = "SELECT checkpoint FROM sessions WHERE id='" + session.SessionId + "'";
        Assert.Equal(DBNull.Value, command.ExecuteScalar());
        command.CommandText = "DROP TRIGGER terminal_fault";
        command.ExecuteNonQuery();
        store.Observe(run, "completed", "hello");
        store.Observe(run, "completed", "hello");
        Assert.Equal(1, store.Session("owner", session.SessionId).Revision);
        Assert.Equal("saved", store.Checkpoint(run.RunId, "agent", "binding"));
    }

    [Fact]
    public void NativeCompletionWakeupSurvivesAnOlderDispatcherSuspension()
    {
        Admit();
        var run = store.Next()!.Value.Run;
        store.ResumeOperation(run.RunId);
        store.WaitQuestions(run, []);
        Assert.Equal("resuming", store.Get("owner", run.RunId).State);
        store.Release(run.RunId);
        var resumed = store.Next()!.Value.Run;
        store.Observe(resumed, "completed", "done");
        store.ResumeOperation(run.RunId);
        Assert.Equal("completed", store.Get("owner", run.RunId).State);
    }

    [Fact]
    public void AgentCheckpointsAreIndependentAndCommitTogether()
    {
        var session = store.CreateSession("owner", "echo");
        store.Admit("owner", new("echo", session.WorkflowVersion!, "hello", "first", session.SessionId, "fp"));
        var run = store.Next()!.Value.Run;
        Parallel.Invoke(() => store.StageCheckpoint(run.RunId, "agent-a", "provider-a", "first"),
            () => store.StageCheckpoint(run.RunId, "agent-b", "provider-b", "second"));
        Assert.Equal("first", store.Checkpoint(run.RunId, "agent-a", "provider-a"));
        Assert.Equal("second", store.Checkpoint(run.RunId, "agent-b", "provider-b"));
        Assert.Throws<InvalidDataException>(() => store.Checkpoint(run.RunId, "agent-a", "changed"));
        store.Observe(run, "completed", "hello");
        var next = store.Admit("owner", new("echo", session.WorkflowVersion!, "again", "second", session.SessionId, "fp"));
        Assert.Equal("first", store.Checkpoint(next.RunId, "agent-a", "provider-a"));
        Assert.Equal("second", store.Checkpoint(next.RunId, "agent-b", "provider-b"));
        Assert.Null(store.Checkpoint(next.RunId, "another-agent", "provider-a"));
    }

    [Fact]
    public void SkillLoaderRejectsSymlinkedContent()
    {
        var skill = Directory.CreateDirectory(Path.Combine(dir.FullName, "skills", "test"));
        var outside = Path.Combine(dir.FullName, "outside");
        File.WriteAllText(outside, "---\nname: test\ndescription: x\n---\nbody");
        File.CreateSymbolicLink(Path.Combine(skill.FullName, "SKILL.md"), outside);
        Assert.Throws<InvalidDataException>(() => new Skills(skill.Parent!.FullName));
    }
}
