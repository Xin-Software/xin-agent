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
