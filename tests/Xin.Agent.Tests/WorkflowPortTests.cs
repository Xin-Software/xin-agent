using System.Text.Json;
using Xin.Agent.Core;
using Xunit;

namespace Xin.Agent.Tests;

public sealed class WorkflowPortTests
{
    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);
    private static Catalog Catalog()
    {
        var catalog = new Catalog();
        catalog.RegisterActivity(new("Choice", ["text"], [], [], [], Human: true, DynamicExits: true, NativeType: "Test.Choice"));
        catalog.RegisterActivity(new("Set variable", ["variable", "op"], ["done"], [], [], NativeType: "Test.Set"));
        catalog.RegisterActivity(new("Workflow Input", [], ["done"], [], [], NativeType: "Test.Input"));
        catalog.RegisterActivity(new("Return", [], ["done"], [], [], NativeType: "Test.Return"));
        catalog.RegisterActivity(new("Parallel", [], [], [], [], DynamicExits: true, NativeType: "Test.Parallel"));
        catalog.RegisterActivity(new("Condition", ["op"], ["true", "false"], [], [], NativeType: "Test.Condition"));
        catalog.RegisterActivity(new("Call workflow", ["tools"], ["done"], [], [], NativeType: "Test.Call"));
        return catalog;
    }

    private static WorkflowDesign Design() => new("ports-test", "Ports", "entry",
    [
        new("choose", "Choose", "Choice", "Select a value", [
            new("count", "Count", "assign", Output: new(Json("""{"type":"integer"}"""), Json("42"))),
            new("skip", "Skip", "skip-return", Output: new(Json("""{"type":"null"}"""), Json("null"))),
            new("operational", "Propagate", "op-return")
        ]),
        new("assign", "Assign", "Set variable", "", [new("done", "Done", "ret")],
            Variable: "count", Op: "set", Value: new("reference", Source: "ports.choose.count")),
        new("entry", "Input", "Workflow Input", "", [new("done", "Continue", "choose")]),
        new("ret", "Return", "Return", "", [new("done", "Done", "$finish")], Value: new("reference", Source: "vars.count"), Outcome: "done"),
        new("skip-return", "Skip", "Return", "", [new("done", "Done", "$finish")], Value: new("literal", Json("0")), Outcome: "done"),
        new("op-return", "Propagate", "Return", "", [new("done", "Done", "$finish")])
    ], Callable: new("Choice values", new("schema", Contract: Json("""{"type":"null"}""")), [],
        [new("done", "Done", Json("""{"type":"integer"}"""))]),
        Data: new(2, [new("count", "run", Json("""{"type":"integer"}"""))]), Scheduling: "explicit");

    [Fact]
    public void ObsoleteRepresentationsCannotBePublished()
    {
        var graph = Design();
        foreach (var obsolete in new[] {
            graph with { Data = null },
            graph with { Scheduling = null },
            graph with { Callable = null },
            graph with { Callable = graph.Callable! with { Outcomes = null } }
        })
            Assert.Contains(obsolete.Check(Catalog()), error => error.Contains("Recreate obsolete development definitions"));
    }

    [Fact]
    public void IndependentOptionContractsValidateAndLabelsDoNotIdentifyValues()
    {
        var graph = Design();
        Assert.Empty(graph.Check(Catalog()));
        var renamed = graph with { Rows = [graph.Rows[0] with { Routes = graph.Rows[0].Routes.Select(r => r with { Label = "Renamed " + r.Id }).ToArray() }, graph.Rows[1], .. graph.Rows.Skip(2)] };
        Assert.Empty(renamed.Check(Catalog()));
        var typed = new TypedWorkflow(renamed, Catalog());
        Assert.Equal("integer", typed.SourceSchema("ports.choose.count").Type);
        Assert.Equal("null", typed.SourceSchema("ports.choose.skip").Type);
        var value = typed.ResolveValue(graph.Rows[1].Value!, key => key == "ports.choose.count" ? new Successful<JsonElement>(Json("42")) : throw new KeyNotFoundException(key));
        Assert.Equal(42, value.GetInt32());
        Assert.Throws<InvalidDataException>(() => typed.SourceSchema("choose"));
    }

    [Fact]
    public void OtherOutcomeAndChangedContractCannotSatisfyAConsumer()
    {
        var graph = Design();
        var wrongPath = graph with { Rows = [graph.Rows[0], graph.Rows[1] with { Value = new("reference", Source: "ports.choose.skip") }, .. graph.Rows.Skip(2)] };
        Assert.Contains(wrongPath.Check(Catalog()), e => e.Contains("not available"));
        var changed = graph with { Rows = [graph.Rows[0] with { Routes = [graph.Rows[0].Routes[0] with { Output = new(Json("""{"type":"string"}"""), Json("\"42\"")) }, graph.Rows[0].Routes[1], graph.Rows[0].Routes[2]] }, graph.Rows[1], .. graph.Rows.Skip(2)] };
        Assert.Contains(changed.Check(Catalog()), e => e.Contains("incompatible"));
        var missing = graph with { Rows = [graph.Rows[0] with { Routes = [graph.Rows[0].Routes[0] with { Output = null }, graph.Rows[0].Routes[1], graph.Rows[0].Routes[2]] }, graph.Rows[1], .. graph.Rows.Skip(2)] };
        Assert.Contains(missing.Check(Catalog()), e => e.Contains("each Choice option"));
    }

    [Fact]
    public void LiteralTypesAndNamedContractsAreCheckedAtPublication()
    {
        var graph = Design();
        var bad = graph with { Rows = [graph.Rows[0] with { Routes = [graph.Rows[0].Routes[0] with { Output = new(Json("""{"type":"integer"}"""), Json("\"42\"")) }, graph.Rows[0].Routes[1], graph.Rows[0].Routes[2]] }, graph.Rows[1], .. graph.Rows.Skip(2)] };
        Assert.NotEmpty(bad.Check(Catalog()));
        var local = graph with
        {
            LocalTypes = new() { ["Count"] = Json("""{"type":"integer"}""") },
            Rows = [graph.Rows[0] with { Routes = [graph.Rows[0].Routes[0] with { Output = new(Json("""{"$ref":"local:Count"}"""), Json("42")) }, graph.Rows[0].Routes[1], graph.Rows[0].Routes[2]] }, graph.Rows[1], .. graph.Rows.Skip(2)]
        };
        Assert.Empty(local.Check(Catalog()));
        Assert.Equal("integer", local.PinTypes(Catalog()).Rows[0].Routes[0].Output!.Schema.GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("string", "\"[1,2]\"")]
    [InlineData("boolean", "false")]
    [InlineData("null", "null")]
    [InlineData("integer", "0")]
    public void PortValuesPreserveTheirLogicalRepresentation(string type, string value)
    {
        var graph = Design();
        graph = graph with
        {
            Rows = [graph.Rows[0] with { Routes = [
            graph.Rows[0].Routes[0] with { Output = new(JsonSerializer.SerializeToElement(new { type }), Json(value)) },
            graph.Rows[0].Routes[1], graph.Rows[0].Routes[2]] }, graph.Rows[1], ..graph.Rows.Skip(2)]
        };
        var resolved = new TypedWorkflow(graph, Catalog()).ResolveValue(new("reference", Source: "ports.choose.count"), key => key == "ports.choose.count" ? new Successful<JsonElement>(Json(value)) : throw new KeyNotFoundException(key));
        Assert.True(JsonElement.DeepEquals(Json(value), resolved));
    }

    private static WorkflowDesign Boundary() => new("boundary", "Boundary", "entry", [
        new("entry", "Input", "Workflow Input", "", [new("done", "Continue", "ret")]),
        new("ret", "Return", "Return", "", [new("done", "Done", "$finish")], Value: new("reference", Source: "ports.entry.done"), Outcome: "done")
    ], Callable: new("Typed method", new("schema", Contract: Json("""{"type":"integer"}""")), [], [new("done", "Done", Json("""{"type":"integer"}"""))]),
        Data: new(2, []), Scheduling: "explicit");

    [Fact]
    public void ExplicitBoundaryValidatesItsIndependentContract()
    {
        var graph = Boundary();
        Assert.Empty(graph.Check(Catalog()));
        var wrong = graph with { Rows = [graph.Rows[0], graph.Rows[1] with { Value = new("literal", Json("\"42\"")) }] };
        Assert.NotEmpty(wrong.Check(Catalog()));
        Assert.Equal(graph.Callable, wrong.Callable);
        Assert.Contains((graph with { Start = "ret" }).Check(Catalog()), e => e.Contains("exactly one Workflow Input"));
        Assert.Contains((graph with { Rows = [graph.Rows[0] with { Routes = [new("done", "Done", "$finish")] }] }).Check(Catalog()), e => e.Contains("Return activity"));
        Assert.Contains((graph with { Rows = [graph.Rows[0], graph.Rows[1] with { Routes = [new("done", "Again", "entry")] }] }).Check(Catalog()), e => e.Contains("reactivated"));
    }

    [Fact]
    public void MutuallyExclusiveReturnsImplementTheSameDeclaredContract()
    {
        var graph = Boundary();
        graph = graph with
        {
            Rows = [graph.Rows[0] with { Routes = [new("done", "Continue", "condition")] },
            new("condition", "Condition", "Condition", "", [new("true", "Yes", "ret"), new("false", "No", "other"), new("operational", "Propagate", "op")],
                Op: "greater", Value: new("reference", Source: "ports.entry.done"), Right: new("literal", Json("0"))),
            graph.Rows[1], graph.Rows[1] with { Id = "other", Value = new("literal", Json("0")) },
            new("op", "Propagate", "Return", "", [new("done", "Done", "$finish")])]
        };
        Assert.Empty(graph.Check(Catalog()));
    }

    [Fact]
    public void ReturnCannotRaceAnotherParallelBranch()
    {
        var graph = Boundary();
        graph = graph with
        {
            Rows = [graph.Rows[0] with { Routes = [new("done", "Continue", "fork")] },
            new("fork", "Fork", "Parallel", "", [new("left", "Left", "ret"),new("right", "Right", "other")]),
            graph.Rows[1], graph.Rows[1] with { Id = "other" }]
        };
        Assert.Contains(graph.Check(Catalog()), e => e.Contains("another parallel branch"));
    }

    private static WorkflowDesign NamedBoundary() => Boundary() with
    {
        Callable = Boundary().Callable! with
        {
            Outcomes = [
            new("accepted", "Accepted", Json("""{"type":"integer"}""")),
            new("absent", "Not found", Json("""{"type":"null"}"""))]
        },
        Data = new(2, []),
        Rows = [Boundary().Rows[0], Boundary().Rows[1] with { Outcome = "accepted" }]
    };

    [Fact]
    public void ReturnSelectsAnIndependentPublicOutcome()
    {
        var graph = NamedBoundary();
        Assert.Empty(graph.Check(Catalog()));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<WorkflowData>("""{"version":2,"variables":[],"result":{"type":"integer"}}""", new JsonSerializerOptions(JsonSerializerDefaults.Web) { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow }));
        Assert.NotEmpty((graph with { Rows = [graph.Rows[0], graph.Rows[1] with { Outcome = "absent" }] }).Check(Catalog()));
        Assert.NotEmpty((graph with { Rows = [graph.Rows[0], graph.Rows[1] with { Outcome = "unknown" }] }).Check(Catalog()));
        Assert.Empty((graph with { Rows = [graph.Rows[0], graph.Rows[1] with { Outcome = "absent", Value = new("literal", Json("null")) }] }).Check(Catalog()));
        var duplicate = graph with { Callable = graph.Callable! with { Outcomes = [graph.Callable.Outcomes![0], graph.Callable.Outcomes[0]] } };
        Assert.NotEmpty(duplicate.Check(Catalog()));
        Assert.Throws<System.Text.Json.JsonException>(() => System.Text.Json.JsonSerializer.Deserialize<CallableContract>(
            """{"description":"obsolete","input":{"type":"schema","contract":{"type":"integer"}},"output":{"type":"integer"},"grants":[],"outcomes":[]}""", WorkflowDesign.Json));
        var local = graph with
        {
            LocalTypes = new() { ["Count"] = Json("""{"type":"integer"}""") },
            Callable = graph.Callable! with { Outcomes = [new("accepted", "Accepted", Json("""{"$ref":"local:Count"}"""))] }
        };
        Assert.Empty(local.Check(Catalog()));
        Assert.Equal("integer", local.PinTypes(Catalog()).Callable!.Outcomes![0].Schema.GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("string", "\"[1,2]\"")]
    [InlineData("integer", "42")]
    [InlineData("boolean", "false")]
    [InlineData("null", "null")]
    [InlineData("object", "{\"accepted\":true}")]
    public void NamedCallableResultsRetainLogicalValuesAndOutcomeIdentity(string type, string wire)
    {
        var target = new CallableWorkflow("review", "review", "revision", "Review", new("schema", Contract: Json("""{"type":"string"}""")), [],
            [new("result", "Result", JsonSerializer.SerializeToElement(new { type }))]);
        var decoded = Assert.IsType<JsonElement>(target.DecodeResult("result", wire));
        Assert.True(JsonElement.DeepEquals(Json(wire), decoded));
        var envelope = JsonSerializer.SerializeToElement(target.ModelResult("result", wire));
        Assert.Equal("result", envelope.GetProperty("outcome").GetString());
        Assert.True(JsonElement.DeepEquals(decoded, envelope.GetProperty("value")));
        Assert.Throws<InvalidDataException>(() => target.DecodeResult("unknown", wire));
        Assert.Throws<InvalidDataException>(() => target.DecodeResult(null, wire));
    }

    [Fact]
    public void CallablePortsUseStableAssignmentAndOutcomeIdentity()
    {
        var catalog = Catalog();
        var child = NamedBoundary().Callable!;
        var target = new CallableWorkflow("child", "child", "revision", "Child", child.Input, [], child.Outcomes);
        catalog.RegisterCallable(target);
        var call = new WorkflowRow("call", "Call", "Call workflow", "", [], Tools: [target.Binding], Value: new("literal", Json("42")));
        call = call with { Routes = target.Outcomes!.Select(o => new WorkflowRoute(WorkflowOutcome.PortId("call", o.Id), o.Label, "$finish")).ToArray() };
        var graph = NamedBoundary() with { Rows = [call] };
        var typed = new TypedWorkflow(graph, catalog);
        var ports = typed.DeclaredOutcomes(call);
        Assert.Equal(WorkflowOutcome.PortId("call", "accepted"), ports[0].Id);
        Assert.Equal("integer", typed.SourceSchema("ports.call." + ports[0].Id).Type);
        Assert.Equal("null", typed.SourceSchema("ports.call." + ports[1].Id).Type);
        Assert.Throws<InvalidDataException>(() => typed.SourceSchema("call"));
        var infer = call with { Kind = "Inference", ToolAssignmentIds = new() { [target.Binding] = "assigned" }, ResponseSchema = Json("""{"type":"boolean"}""") };
        var projected = typed.DeclaredOutcomes(infer);
        Assert.Equal("response", projected[0].Id);
        Assert.Equal("boolean", projected[0].Schema.GetProperty("type").GetString());
        Assert.Equal(WorkflowOutcome.PortId("assigned", "accepted"), projected[1].Id);
        Assert.NotEqual(projected[1].Id, WorkflowOutcome.PortId("other-assignment", "accepted"));
        Assert.Equal(projected.Select(p => p.Id), typed.DeclaredOutcomes(infer with { Title = "Renamed" }).Select(p => p.Id));
        Assert.Throws<InvalidDataException>(() => typed.DeclaredOutcomes(infer with { ToolAssignmentIds = [] }));
    }

    [Fact]
    public void FailureIsSmallClosedAndEvidenceIsOptional()
    {
        TypedWorkflow.Failure.Validate(Json("""{"code":"invalid","message":"Invalid result."}"""));
        TypedWorkflow.Failure.Validate(Json("""{"code":"invalid","message":"Invalid result.","evidence":{"runId":"run","visitId":"visit"}}"""));
        Assert.Throws<InvalidDataException>(() => TypedWorkflow.Failure.Validate(Json("""{"code":"invalid","message":"Invalid result.","details":{}}""")));
        Assert.Throws<InvalidDataException>(() => TypedWorkflow.Failure.Validate(Json("""{"code":"invalid","message":"Invalid result.","evidence":{"runId":"run"}}""")));
    }
}
