using System.Text.Json;
using System.Text.Json.Nodes;
using Xin.Agent.Core;
using Xunit;

namespace Xin.Agent.Tests;

public sealed class WorkflowSchedulingTests
{
    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);
    private static Catalog Catalog()
    {
        var catalog = new Catalog();
        foreach (var kind in new[] { "Workflow Input", "Return", "Merge", "Join", "Text input" })
            catalog.RegisterActivity(new(kind, [], ["done"], [], [], NativeType: "Test." + kind.Replace(" ", "")));
        catalog.RegisterActivity(new("Parallel", [], [], [], [], DynamicExits: true, NativeType: "Test.Parallel"));
        catalog.RegisterActivity(new("Set variable", ["text", "op", "variable", "variableScope"], ["done"], [], ["result"], NativeType: "Test.SetVariable"));
        catalog.RegisterActivity(new("Condition", ["op"], ["true", "false"], [], [], NativeType: "Test.Condition"));
        return catalog;
    }

    private static WorkflowDesign Parallel() => new("explicit-join", "Explicit Join", "entry", [
        new("entry", "Input", "Workflow Input", "", [new("done", "Continue", "fork")]),
        new("fork", "Parallel", "Parallel", "", [new("left", "Left", "left"), new("right", "Right", "right")]),
        new("left", "Left", "Text input", "Left?", [new("done", "Done", "join")]),
        new("right", "Right", "Text input", "Right?", [new("done", "Done", "join")]),
        new("join", "Join", "Join", "", [new("done", "Done", "ret")]),
        new("ret", "Return", "Return", "", [new("done", "Done", "$finish")],
            Value: new("template", Json("\"{{ports.left.done}} / {{ports.right.done}}\"")), Outcome: "done")
    ], Callable: new("Join two questions", new("schema", Contract: Json("""{"type":"boolean"}""")), [],
        [new("done", "Done", Json("""{"type":"string"}"""))]), Data: new(2, []), Scheduling: "explicit");

    [Fact]
    public void RecoveryVariableReadsConflictWithParallelWrites()
    {
        var graph = Parallel();
        graph = graph with
        {
            Data = new(2, [new("shared", "run", Json("{\"type\":\"string\"}"), Json("\"initial\""))]),
            Rows = graph.Rows.Select(r => r.Id == "left"
                ? r with { Kind = "Set variable", Variable = "shared", Op = "set", Value = new("literal", Json("\"updated\"")) }
                : r.Id == "right" ? r with { RecoveryInput = new("reference", Source: "vars.shared") } : r).ToArray()
        };
        Assert.Contains(graph.Check(Catalog()), e => e.Contains("Concurrent branches access the same variable"));
        graph = graph with { Rows = graph.Rows.Select(r => r with { RecoveryInput = null }).ToArray() };
        Assert.DoesNotContain(graph.Check(Catalog()), e => e.Contains("Concurrent branches access the same variable"));
    }

    [Fact]
    public void ExplicitJoinMakesBothInputsAvailableAndPinsNativeMetadata()
    {
        var graph = Parallel();
        var catalog = Catalog();
        Assert.Empty(graph.Check(catalog));
        var body = JsonNode.Parse(graph.Native(catalog))!;
        var nodes = body["root"]!["activities"]!.AsArray();
        Assert.Equal("Merge", nodes.Single(n => (string?)n!["id"] == "join")!["customProperties"]!["mergeMode"]!.GetValue<string>());
        Assert.Equal("Cascade", nodes.Single(n => (string?)n!["id"] == "left")!["customProperties"]!["mergeMode"]!.GetValue<string>());
        var restored = WorkflowDesign.Read(Json(body.ToJsonString()), catalog);
        Assert.True(restored.UsesExplicitScheduling);
        Assert.Empty(restored.Check(catalog));
        nodes.Single(n => (string?)n!["id"] == "join")!["customProperties"]!["mergeMode"] = "Race";
        Assert.Throws<InvalidDataException>(() => WorkflowDesign.Read(Json(body.ToJsonString()), catalog));
    }

    [Fact]
    public void ExclusiveOperationalAndSuccessfulEdgesRequireMergeBeforeStrictJoin()
    {
        var graph = Parallel();
        var unsafeGraph = graph with
        {
            Rows = graph.Rows.Select(row => row.Id == "left"
            ? row with { Routes = [.. row.Routes, new("operational", "Propagate", "join")] } : row).ToArray()
        };
        Assert.Contains(unsafeGraph.Check(Catalog()), error => error.Contains("Mutually exclusive outcomes"));
        var merged = unsafeGraph with
        {
            Rows = [.. unsafeGraph.Rows.Select(row => row.Id == "left"
            ? row with { Routes = row.Routes.Select(route => route with { To = "merge-left" }).ToArray() } : row),
            new("merge-left", "Merge", "Merge", "", [new("done", "Done", "join")])]
        };
        Assert.Empty(merged.Check(Catalog()));
    }

    [Theory]
    [InlineData("Merge", "mutually exclusive")]
    [InlineData("Text input", "explicit Merge")]
    public void ParallelPathsCannotUseAlternativeOrImplicitConvergence(string kind, string diagnostic)
    {
        var graph = Parallel();
        graph = graph with { Rows = graph.Rows.Select(r => r.Id == "join" ? r with { Kind = kind } : r).ToArray() };
        Assert.Contains(graph.Check(Catalog()), e => e.Contains(diagnostic));
    }

    [Fact]
    public void AlternativesNeedMergeAndDoNotGuaranteeEitherBranchValue()
    {
        var graph = Parallel();
        graph = graph with
        {
            Rows = graph.Rows.Select(r => r.Id switch
        {
            "fork" => r with
            {
                Kind = "Condition",
                Op = "equals",
                Value = new("reference", Source: "ports.entry.done"),
                Right = new("literal", Json("true")),
                Routes = [new("true", "Yes", "left"), new("false", "No", "right"), new("operational", "Propagate", "join")]
            },
            "join" => r with { Kind = "Merge" },
            "ret" => r with { Value = new("literal", Json("\"Merged\"")) },
            _ => r
        }).ToArray()
        };
        Assert.Empty(graph.Check(Catalog()));
        var unsafeValue = graph with { Rows = graph.Rows.Select(r => r.Id == "ret" ? r with { Value = new("reference", Source: "ports.left.done") } : r).ToArray() };
        Assert.Contains(unsafeValue.Check(Catalog()), e => e.Contains("not available"));
        var strict = graph with { Rows = graph.Rows.Select(r => r.Id == "join" ? r with { Kind = "Join" } : r).ToArray() };
        Assert.Contains(strict.Check(Catalog()), e => e.Contains("guaranteed contribution"));
    }

    [Fact]
    public void AlternativesRequireAnOperationalContinuationWithoutAnApplicationPayload()
    {
        var graph = Parallel();
        graph = graph with
        {
            Rows = [graph.Rows[0], graph.Rows[1] with
        {
            Kind = "Condition", Op = "equals", Value = new("reference", Source:"ports.entry.done"), Right = new("literal", Json("true")),
            Routes = [new("true", "Yes", "left"), new("false", "No", "right"), new("operational", "Propagate", "op-return")]
        }, graph.Rows[2], graph.Rows[3], graph.Rows[4] with { Kind = "Merge" }, graph.Rows[5] with { Value = new("literal", Json("{}")) },
            new("op-return", "Propagate", "Return", "", [new("done", "Done", "$finish")])
        ]
        };
        // A literal Return still has to satisfy its successful contract.
        graph = graph with { Rows = graph.Rows.Select(r => r.Id == "ret" ? r with { Value = new("literal", Json("\"merged\"")) } : r).ToArray() };
        Assert.Empty(graph.Check(Catalog()));
        var missing = graph with { Rows = graph.Rows.Where(r => r.Id != "op-return").Select(r => r.Id == "fork" ? r with { Routes = r.Routes.Where(e => e.Id != "operational").ToArray() } : r).ToArray() };
        Assert.Contains(missing.Check(Catalog()), e => e.Contains("explicit operational continuation"));
        var unsafeReturn = graph with { Rows = graph.Rows.Select(r => r.Id == "left" ? r with { Routes = [new("done", "Continue", "op-return")] } : r).ToArray() };
        Assert.Contains(unsafeReturn.Check(Catalog()), e => e.Contains("guaranteed operational continuation"));
    }

    [Fact]
    public void ExplicitSchedulingRejectsUnqualifiedCyclesAndPrematureReturns()
    {
        var graph = Parallel();
        var cyclic = graph with { Rows = graph.Rows.Select(r => r.Id == "join" ? r with { Routes = [new("done", "Again", "fork")] } : r).ToArray() };
        Assert.Contains(WorkflowConnections.Validate(cyclic, Catalog()), e => e.Contains("acyclic"));
        var premature = graph with { Rows = graph.Rows.Where(r => r.Id != "join").Select(r => r.Id is "left" or "right" ? r with { Routes = [new("done", "Done", "ret")] } : r).ToArray() };
        Assert.Contains(premature.Check(Catalog()), e => e.Contains("explicit Merge"));
        Assert.Contains((graph with { Scheduling = null }).Check(Catalog()), e => e.Contains("explicit scheduling"));
    }
}
