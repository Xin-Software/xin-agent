using System.Text.Json;
using Xin.Agent.Core;
using Xunit;

namespace Xin.Agent.Tests;

public sealed class WorkflowCancellationTests
{
    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);
    private static Catalog Catalog()
    {
        var catalog = new Catalog();
        foreach (var kind in new[] { "Workflow Input", "Return", "Cancel", "Text input", "Wait for settlement" })
            catalog.RegisterActivity(new(kind, [], ["done"], [], [], NativeType: "Test." + kind.Replace(" ", "")));
        catalog.RegisterActivity(new("Race", [], [], [], [], DynamicExits: true, NativeType: "Test.Race"));
        catalog.RegisterActivity(new("Parallel", [], [], [], [], DynamicExits: true, NativeType: "Test.Parallel"));
        return catalog;
    }

    private static WorkflowDesign Design() => new("cancel", "Cancel", "entry", [
        new("entry", "Input", "Workflow Input", "", [new("done", "Continue", "cancel")]),
        new("cancel", "Cancel", "Cancel", "", [new("done", "Continue", "ret")]),
        new("ret", "Return", "Return", "", [new("done", "Done", "$finish")], Value: new("literal", Json("null")), Outcome: "done")
    ], Callable: new("Cancellation", new("schema", Contract: Json("""{"type":"null"}""")), null, [], [new("done", "Done", Json("""{"type":"null"}"""))]), Data: new(2, []), Scheduling: "explicit");

    [Theory]
    [InlineData("ret", "cancel")]
    [InlineData("cancel", "cancel")]
    [InlineData("cancel", "unknown")]
    public void CancellationCannotBeFabricatedOrAppliedToBoundaries(string activity, string source)
    {
        var graph = Design();
        Assert.Empty(graph.Check(Catalog()));
        graph = graph with { Rows = graph.Rows.Select(r => r.Id == activity ? r with { CancellationSources = [source] } : r).ToArray() };
        Assert.Contains(graph.Check(Catalog()), e => e.Contains("distinct cancellation sources"));
    }

    [Fact]
    public void RaceContractsAreIndependentAndCyclicContractDiscoveryIsBounded()
    {
        var graph = Design() with
        {
            Rows = [
            new("text", "Text", "Text input", "", [new("done", "Done", "race")]),
            new("count", "Count", "Text input", "", [new("done", "Done", "race")], ResponseSchema: Json("""{"type":"integer"}""")),
            new("race", "Race", "Race", "", [])
        ]
        };
        var typed = new TypedWorkflow(graph, Catalog());
        var ports = typed.DeclaredOutcomes(graph.Rows[2]);
        Assert.Equal(new[] { "string", "integer" }, ports.Select(p => p.Schema.GetProperty("type").GetString()));
        Assert.Equal(WorkflowOutcome.PortId("race", "text"), ports[0].Id);
        Assert.Throws<InvalidDataException>(() => typed.SourceSchema("race"));
        var cyclic = graph with
        {
            Rows = [
            new("first", "First", "Race", "", [new("done", "Done", "second")]),
            new("second", "Second", "Race", "", [new("done", "Done", "first")])
        ]
        };
        Assert.Throws<InvalidDataException>(() => new TypedWorkflow(cyclic, Catalog()).DeclaredOutcomes(cyclic.Rows[0]));
    }
}
