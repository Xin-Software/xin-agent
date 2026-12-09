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
        "xin-echo-v1",
        "Copy a string",
        new("string"),
        new("string"),
        ["tool/service_name", "workflow/copy"]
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
        store.Admit("owner", new("echo", "xin-echo-v1", "root", "root", null, "root"));
        parent = store.Next()!.Value.Run;
    }

    public void Dispose()
    {
        store.Dispose();
        directory.Delete(true);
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
        WorkflowCall[] batch = [new("a", target.Binding, "a"), new("b", target.Binding, "b")];
        Assert.Throws<InvalidOperationException>(() =>
            store.BeginCalls(
                parent.RunId,
                "visit",
                "bookmark",
                [batch[0], new("other", "unknown", "")]
            )
        );
        Assert.Empty(store.Children("owner", parent.RunId));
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
                [new("a", target.Binding, "different")]
            )
        );
        Assert.Throws<ApiError>(() => store.Children("other", parent.RunId));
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
        store.Observe(first, "completed", "one");
        Assert.False(store.Ready(parent.RunId, "visit"));
        store.Observe(second, "completed", "two");
        Assert.True(store.Ready(parent.RunId, "visit"));
        Assert.Equal(2, store.Consume(parent.RunId, "visit").Count);
        Assert.Throws<InvalidOperationException>(() => store.Consume(parent.RunId, "visit"));
        Assert.False(store.MatchesBookmark(parent.RunId, "visit", "bookmark"));
        Assert.True(store.MatchesBookmark(parent.RunId, "another-visit", "human"));
        Assert.False(store.Waiting(parent.RunId, "visit"));
        Assert.Equal(2, store.Events("owner", parent.RunId, 0, eventType: "tool.completed").Count);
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
                [new("direct", target.Binding, "input")]
            );
            store.WaitQuestions(current, ["visit"]);
            current = store.Next()!.Value.Run;
        }
        Assert.Throws<InvalidOperationException>(() =>
            store.BeginCalls(
                current.RunId,
                "visit",
                "mark",
                [new("direct", target.Binding, "input")]
            )
        );
        Assert.Empty(store.Children("owner", current.RunId));
        store.Cancel("owner", parent.RunId);
        Assert.Equal("cancelling", store.Get("owner", current.RunId).State);
        Assert.Throws<InvalidOperationException>(() =>
            store.BeginCalls(
                current.RunId,
                "late",
                "mark",
                [new("direct", target.Binding, "input")]
            )
        );
    }
}
