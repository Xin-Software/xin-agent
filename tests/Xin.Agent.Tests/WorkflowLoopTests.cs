using System.Text.Json;
using System.Text.Json.Nodes;
using Xin.Agent.Core;
using Xunit;

namespace Xin.Agent.Tests;

public sealed class WorkflowLoopTests
{
    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);

    [Fact]
    public void LoopChecksCarriedContractAndPinsNativeStructure()
    {
        var catalog = new Catalog();
        foreach (var kind in new[] { "Workflow Input", "Return" })
            catalog.RegisterActivity(new(kind, [], ["done"], [], [], NativeType: "Test." + kind.Replace(" ", "")));
        catalog.RegisterActivity(new("Loop", ["tools"], [], [], [], DynamicExits: true, NativeType: "Xin.LoopBlock"));
        var integer = Json("""{"type":"integer"}""");
        var target = new CallableWorkflow("body", "body", "revision", "Body", new("schema", Contract: integer), null, [],
            [new("repeat", "Repeat", integer), new("done", "Done", integer)]);
        catalog.RegisterCallable(target);
        var outcome = WorkflowOutcome.PortId("loop", "done");
        var graph = new WorkflowDesign("loop-test", "Loop", "entry", [
            new("entry", "Input", "Workflow Input", "", [new("done", "Continue", "loop")]),
            new("loop", "Loop", "Loop", "", [new(outcome, "Done", "ret")], Tools: [target.Binding], Value: new("reference", Source: "ports.entry.done"), RepeatOutcome: "repeat"),
            new("ret", "Return", "Return", "", [new("done", "Done", "$finish")], Value: new("reference", Source: "ports.loop." + outcome), Outcome: "done")
        ], Callable: new("Loop", target.Input, null, [], [new("done", "Done", integer)]), Data: new(2, []), Scheduling: "explicit");
        Assert.Empty(graph.Check(catalog));
        var native = JsonNode.Parse(graph.Native(catalog))!;
        Assert.Empty(WorkflowDesign.Read(Json(native.ToJsonString()), catalog).Check(catalog));
        var loop = native["root"]!["activities"]!.AsArray().Single(n => (string?)n!["id"] == "loop")!;
        Assert.Equal("Elsa.While", (string?)loop["iterations"]!["type"]);
        loop["iterations"]!["condition"]!["expression"]!["type"] = "JavaScript";
        Assert.Throws<InvalidDataException>(() => WorkflowDesign.Read(Json(native.ToJsonString()), catalog));
        var missing = graph with { Rows = graph.Rows.Select(r => r.Id == "loop" ? r with { RepeatOutcome = "unknown" } : r).ToArray() };
        Assert.Contains(missing.Check(catalog), e => e.Contains("repeat outcome compatible"));
    }
}
