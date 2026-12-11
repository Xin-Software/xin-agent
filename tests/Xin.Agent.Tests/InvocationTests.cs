using Xin.Agent.Core;
using Xin.Agent.Persistence.Sqlite;
using Xunit;

namespace Xin.Agent.Tests;

public sealed class InvocationTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private readonly CallableWorkflow target = new(
        "copy",
        "echo",
        "xin-echo-v2",
        "Copy a string",
        new("schema", Contract: System.Text.Json.JsonSerializer.SerializeToElement(new { type = "string" })),
        ["tool/service_name", "workflow/copy"],
        [new("done", "Done", System.Text.Json.JsonSerializer.SerializeToElement(new { type = "string" }))]
    );
    private readonly RunStore store;
    private readonly Run parent;

    public InvocationTests()
    {
        var catalog = new Catalog();
        catalog.RegisterCallable(target);
        store = new RunStore(
            Path.Combine(directory.FullName, "xin.db"),
            new ExecutionLimits(Calls: 2),
            catalog: catalog
        );
        store.Admit("owner", new("echo", "xin-echo-v2", "root", "root", null, "root"));
        parent = store.Next()!.Value.Run;
    }

    public void Dispose()
    {
        store.Dispose();
        directory.Delete(true);
    }

    [Fact]
    public void ProjectionInvalidationFollowsStatusInteractionsAndInclusiveUsage()
    {
        store.BeginCalls(parent.RunId, "visit", "bookmark", [new("tool", target.Binding, "\"child\"")], true);
        store.WaitQuestions(parent, ["visit"]);
        long Revision(string run) => store.RecordChange("owner", run).Revision;
        var before = Revision(parent.RunId);
        var child = store.Next()!.Value.Run;
        Assert.True(Revision(parent.RunId) > before);
        Assert.Equal("running", Assert.Single(store.ToolInvocations("owner", parent.RunId).Items).Status);
        store.BeginCalls(child.RunId, "nested", "nested-bookmark", [new("nested", target.Binding, "\"grandchild\"")]);
        store.WaitQuestions(child, ["nested"]);
        var grandchild = store.Next()!.Value.Run;
        before = Revision(parent.RunId);
        var childBefore = Revision(child.RunId);
        store.Observe(grandchild, "suspended");
        Assert.True(Revision(child.RunId) > childBefore);
        Assert.Equal(before, Revision(parent.RunId)); // Grandchild status is not a root child projection.
        store.ResumeOperation(grandchild.RunId);
        store.Observe(store.Get("owner", grandchild.RunId), "running");
        grandchild = store.Get("owner", grandchild.RunId);
        store.StageQuestion(grandchild.RunId, "question", "ask", "Confirmation", "Proceed?", "", ["approve", "reject"]);
        before = Revision(parent.RunId);
        store.WaitQuestions(grandchild, ["question"]);
        Assert.True(Revision(parent.RunId) > before); // Root interaction query includes descendants.
        Assert.Contains(store.Interactions("owner", run: parent.RunId), q => q.InteractionId == "question");
        before = Revision(parent.RunId);
        store.Respond("owner", "owner", "question", "approve", 1, "response");
        Assert.True(Revision(parent.RunId) > before);
        store.Observe(store.Get("owner", grandchild.RunId), "running");
        grandchild = store.Get("owner", grandchild.RunId);
        before = Revision(parent.RunId);
        var attempt = store.Reserve(grandchild.RunId, 4, 4);
        Assert.True(Revision(parent.RunId) > before);
        before = Revision(parent.RunId);
        store.Settle(grandchild.RunId, attempt, 2, 2);
        Assert.True(Revision(parent.RunId) > before);
        Assert.Equal(2, store.GetUsage("owner", parent.RunId).ReportedInput);
        before = Revision(parent.RunId);
        store.RecordActivity(grandchild.RunId, "activity", "observation", "activity.started");
        Assert.Equal(before, Revision(parent.RunId)); // Ordinary descendant evidence is not projected.
    }

    [Fact]
    public void SharedRemainingCallBudgetInvalidatesSiblingMetricsButEvidenceDoesNot()
    {
        store.BeginCalls(parent.RunId, "visit", "bookmark", [new("left", target.Binding, "\"left\""), new("right", target.Binding, "\"right\"")]);
        store.WaitQuestions(parent, ["visit"]);
        var left = store.Next()!.Value.Run;
        var right = store.Next()!.Value.Run;
        var before = store.RecordChange("owner", right.RunId).Revision;
        var remaining = store.Snapshot(right.RunId).RemainingCalls;
        var attempt = store.Reserve(left.RunId, 4, 4);
        Assert.Equal(before + 1, store.RecordChange("owner", right.RunId).Revision);
        Assert.Equal(remaining - 1, store.Snapshot(right.RunId).RemainingCalls);
        before = store.RecordChange("owner", right.RunId).Revision;
        store.Accounting.RecordModelResponse(left.RunId, attempt, [new("assistant", "value")]);
        Assert.Equal(before, store.RecordChange("owner", right.RunId).Revision);
    }

    [Theory]
    [InlineData("suspended")]
    [InlineData("resuming")]
    [InlineData("cancelling")]
    [InlineData("cancelled")]
    [InlineData("failed")]
    [InlineData("uncertain")]
    public void CallableToolStatusInvalidatesItsParent(string status)
    {
        store.BeginCalls(parent.RunId, "visit", "bookmark", [new("tool", target.Binding, "\"child\"")], true);
        store.WaitQuestions(parent, ["visit"]);
        var child = store.Next()!.Value.Run;
        var before = store.RecordChange("owner", parent.RunId).Revision;
        store.Observe(child, status);
        Assert.True(store.RecordChange("owner", parent.RunId).Revision > before);
        Assert.Equal(status, Assert.Single(store.ToolInvocations("owner", parent.RunId).Items).Status);
        Assert.Equal(status, Assert.Single(store.ChildInvocations("owner", parent.RunId).Items).State);
    }

    [Fact]
    public void ParentRevisionAndChildStatusRollbackTogether()
    {
        store.BeginCalls(parent.RunId, "visit", "bookmark", [new("tool", target.Binding, "\"child\"")], true);
        store.WaitQuestions(parent, ["visit"]);
        var child = store.Next()!.Value.Run;
        var before = store.RecordChange("owner", parent.RunId);
        var childBefore = store.RecordChange("owner", child.RunId);
        using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Combine(directory.FullName, "xin.db"));
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TRIGGER reject_revision BEFORE UPDATE OF record_revision ON runs BEGIN SELECT RAISE(ABORT,'fault'); END;";
        command.ExecuteNonQuery();
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => store.Observe(child, "suspended"));
        Assert.Equal(before, store.RecordChange("owner", parent.RunId));
        Assert.Equal(childBefore, store.RecordChange("owner", child.RunId));
        command.CommandText = "DROP TRIGGER reject_revision";
        command.ExecuteNonQuery();
        store.Observe(child, "suspended");
        Assert.Equal(before.Revision + 1, store.RecordChange("owner", parent.RunId).Revision);
        Assert.Equal("suspended", Assert.Single(store.ToolInvocations("owner", parent.RunId).Items).Status);
    }

    [Fact]
    public void ExternalPollingProjectionIsIndependentOfRunOutcomeColumns()
    {
        store.CreateExternalIntent(parent.RunId, "contract-revision");
        store.ExternalAccepted(parent.RunId, "remote-operation");
        store.Observe(parent, "suspended");
        var operation = store.DueExternal();
        Assert.NotNull(operation);
        Assert.Equal(parent.RunId, operation.Value.Run.RunId);
        Assert.Null(operation.Value.Run.Outcome);
        Assert.Equal("remote-operation", operation.Value.Id);
        Assert.Equal("contract-revision", operation.Value.Revision);
    }

    [Fact]
    public void TerminalReceiptIsIdempotentButCannotChangeItsOutcomeOrVisit()
    {
        store.SetReply(parent.RunId, "return-visit", "accepted");
        store.SetReply(parent.RunId, "return-visit", "accepted");
        Assert.Throws<InvalidDataException>(() => store.SetReply(parent.RunId, "return-visit", "rejected"));
        Assert.Throws<InvalidDataException>(() => store.SetReply(parent.RunId, "other-visit", "accepted"));
    }

    [Fact]
    public void StructuredContractsValidateNestedResultsAndRejectUnexpectedFields()
    {
        var fields = new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["scores"] = System.Text.Json.JsonSerializer.SerializeToElement(new { type = "array", items = new { type = "number" } })
        };
        var contract = new CallValue("object", fields);
        contract.CheckSchema();
        contract.Validate("""{"scores":[1,2]}""");
        Assert.Throws<InvalidDataException>(() => contract.Validate("""{"scores":[true]}"""));
        Assert.Throws<InvalidDataException>(() => contract.Validate("""{"scores":[],"scores":[]}"""));
        Assert.Throws<InvalidDataException>(() => contract.Validate("""{}"""));
    }

    [Fact]
    public void AdmissionIsAtomicIdempotentAndWaitsForTheExactBookmark()
    {
        WorkflowCall[] batch = [new("a", target.Binding, "\"a\""), new("b", target.Binding, "\"b\"")];
        Assert.Throws<InvalidOperationException>(() =>
            store.BeginCalls(
                parent.RunId,
                "visit",
                "bookmark",
                [batch[0], new("other", "unknown", "")]
            )
        );
        Assert.Empty(store.ChildInvocations("owner", parent.RunId).Items);
        store.BeginCalls(parent.RunId, "visit", "bookmark", batch, true);
        store.BeginCalls(parent.RunId, "visit", "bookmark", batch, true);
        Assert.Null(store.Next());
        Assert.False(store.MatchesBookmark(parent.RunId, "visit", "old"));
        Assert.True(store.MatchesBookmark(parent.RunId, "visit", "bookmark"));
        Assert.Throws<InvalidDataException>(() =>
            store.BeginCalls(
                parent.RunId,
                "visit",
                "bookmark",
                [new("a", target.Binding, "\"different\"")]
            )
        );
        Assert.Throws<ApiError>(() => store.ChildInvocations("other", parent.RunId).Items);
        store.WaitQuestions(parent, ["visit"]);
        var first = store.Next()!.Value.Run;
        var second = store.Next()!.Value.Run;
        var attempts = new[]
        {
            store.Reserve(first.RunId, 4, 4),
            store.Reserve(second.RunId, 4, 4),
        };
        store.Settle(first.RunId, attempts[0], 3, 2);
        store.Settle(second.RunId, attempts[1], 3, 2);
        Assert.Throws<InvalidOperationException>(() => store.Reserve(first.RunId, 4, 4));
        Assert.Equal(2, store.GetUsage("owner", parent.RunId).Calls);
        Assert.Equal(1, store.GetUsage("owner", first.RunId).Calls);
        Assert.Throws<InvalidOperationException>(() =>
            store.DemandResource(first.RunId, "tool", "read_file")
        );
        store.SetReply(first.RunId, "ret", "done");
        store.Observe(first, "completed", "\"one\"");
        Assert.False(store.Ready(parent.RunId, "visit"));
        store.SetReply(second.RunId, "ret", "done");
        store.Observe(second, "completed", "\"two\"");
        Assert.True(store.Ready(parent.RunId, "visit"));
        Assert.Equal(2, store.Consume(parent.RunId, "visit").Count);
        Assert.Throws<InvalidOperationException>(() => store.Consume(parent.RunId, "visit"));
        Assert.False(store.MatchesBookmark(parent.RunId, "visit", "bookmark"));
        Assert.True(store.MatchesBookmark(parent.RunId, "another-visit", "human"));
        Assert.False(store.Waiting(parent.RunId, "visit"));
        Assert.Equal(2, store.ChildInvocations("owner", parent.RunId).Items.Count);
    }

    [Theory]
    [InlineData("completed", false)]
    [InlineData("failed", false)]
    [InlineData("cancelled", false)]
    [InlineData("interrupted", true)]
    [InlineData("uncertain", true)]
    public void ReturnSettlementDistinguishesTerminalChildrenFromUnresolvedEffects(string state, bool unsettled)
    {
        Assert.False(store.HasUnsettledChildren(parent.RunId));
        store.BeginCalls(parent.RunId, "visit", "bookmark", [new("direct", target.Binding, "\"value\"")]);
        Assert.True(store.HasUnsettledChildren(parent.RunId));
        store.WaitQuestions(parent, ["visit"]);
        var child = store.Next()!.Value.Run;
        Assert.True(store.HasUnsettledChildren(parent.RunId));
        if (state == "completed") store.SetReply(child.RunId, "ret", "done");
        store.Observe(child, state, state == "completed" ? "\"value\"" : null);
        Assert.Equal(unsettled, store.HasUnsettledChildren(parent.RunId));
        Assert.False(store.HasUnsettledChildren(child.RunId));
    }

    [Fact]
    public void DepthBoundStopsFurtherAdmissionsAndCancellationCoversTheSubtree()
    {
        var current = parent;
        for (var depth = 0; depth < 4; depth++)
        {
            store.BeginCalls(
                current.RunId,
                "visit",
                "mark",
                [new("direct", target.Binding, "\"input\"")]
            );
            store.WaitQuestions(current, ["visit"]);
            current = store.Next()!.Value.Run;
        }
        Assert.Throws<InvalidOperationException>(() =>
            store.BeginCalls(
                current.RunId,
                "visit",
                "mark",
                [new("direct", target.Binding, "\"input\"")]
            )
        );
        Assert.Empty(store.ChildInvocations("owner", current.RunId).Items);
        store.Cancel("owner", parent.RunId);
        Assert.Equal("cancelling", store.Get("owner", current.RunId).State);
        Assert.Throws<InvalidOperationException>(() =>
            store.BeginCalls(
                current.RunId,
                "late",
                "mark",
                [new("direct", target.Binding, "\"input\"")]
            )
        );
    }
}
