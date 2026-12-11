using System.Text.Json;
using Xin.Agent.Core;
using Xin.Agent.Workflows;
using Xunit;

namespace Xin.Agent.Tests;

public sealed class OperationalInputReviewTests
{
    private static readonly OperationalFailure Failure = new("original", "Original failure", new("run", "failed-visit"));
    private static readonly OperationalCancelled Cancelled = new("cancel", new("run", "cancelled-visit"));
    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
    private static TypedWorkflow Typed() => new(new("test", "Test", "entry", [], Data: new(2,
        [new("first", "run", Json("{\"type\":\"integer\"}")), new("second", "run", Json("{\"type\":\"integer\"}")),
         new("parent", "run", Json("{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}}}"))])), new Catalog());

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ContinuationsAndAvailableDataCombineWithoutEvaluatingUnavailableSuccessfulExpressions(bool failureContinuation)
    {
        var row = new WorkflowRow("consumer", "Consumer", "Construct object", "", [], Value: new("object", Properties: new()
        {
            ["unavailable"] = new("reference", Source: "vars.first"),
            ["operation"] = new("reference", Source: "vars.second"),
            ["invalidConversion"] = new("convert", From: new("literal", Json("\"not-a-number\"")), To: "integer")
        }));
        OperationalValue<JsonElement> continuation = failureContinuation ? Failure : Cancelled;
        OperationalValue<JsonElement> data = failureContinuation ? Cancelled : Failure;
        var result = WorkflowBlock.Inputs(Typed(), row, new Dictionary<string, OperationalValue<JsonElement>> { ["vars.second"] = data }, [new("execution.upstream", continuation)]);
        Assert.Same(Failure, result.Value.Value);
        Assert.Equal(2, result.Contributions.Length);
        Assert.Contains(result.Contributions, c => ReferenceEquals(c.Value.Value, Failure));
        Assert.Contains(result.Contributions, c => ReferenceEquals(c.Value.Value, Cancelled));
    }

    [Fact]
    public void OptionalFallbackRemainsLazyAndUnavailableSourceDoesNotBecomeAnError()
    {
        var typed = Typed();
        var binding = new ValueBinding("coalesce", Source: "vars.parent", Property: "text", Fallback: new("reference", Source: "vars.second"));
        var values = new Dictionary<string, OperationalValue<JsonElement>> { ["vars.second"] = Failure };
        Assert.Empty(typed.OperationalSources(binding, values));
        values["vars.parent"] = new Successful<JsonElement>(Json("{\"text\":\"present\"}"));
        Assert.Empty(typed.OperationalSources(binding, values));
        values["vars.parent"] = new Successful<JsonElement>(Json("{}"));
        Assert.Same(Failure, Assert.Single(typed.OperationalSources(binding, values)).Value.Value);
        values["vars.parent"] = Cancelled;
        Assert.Same(Cancelled, Assert.Single(typed.OperationalSources(binding, values)).Value.Value);
    }

    [Fact]
    public void CompositePreflightUsesTheSameStablePropertyOrderingAsBindingEvaluation()
    {
        var second = new OperationalFailure("second", "Second", new("run", "second"));
        var binding = new ValueBinding("object", Properties: new()
        {
            ["z"] = new("reference", Source: "vars.first"),
            ["a"] = new("reference", Source: "vars.second")
        });
        var values = new Dictionary<string, OperationalValue<JsonElement>> { ["vars.first"] = Failure, ["vars.second"] = second };
        var row = new WorkflowRow("consumer", "Consumer", "Construct Object", "", [], Value: binding);
        Assert.Same(second, Typed().ResolveOperational(binding, values).Value);
        Assert.Same(second, WorkflowBlock.Inputs(Typed(), row, values, []).Value.Value);
    }

    [Fact]
    public void OnlyDynamicallySelectedToolsContributeOperationalArguments()
    {
        var row = new WorkflowRow("agent", "Managed Agent", "Managed Agent", "", [], Tools: ["first", "second"],
            InferenceSettings: new() { ["tools"] = new("literal", Json("[\"second\"]")) },
            ToolArguments: new()
            {
                ["first"] = new() { ["argument"] = new("reference", Source: "vars.first") },
                ["second"] = new() { ["argument"] = new("reference", Source: "vars.second") }
            });
        var result = WorkflowBlock.Inputs(Typed(), row, new Dictionary<string, OperationalValue<JsonElement>>
        {
            ["vars.first"] = Failure,
            ["vars.second"] = Cancelled
        }, []);
        Assert.Same(Cancelled, result.Value.Value);
        Assert.Equal("tool.second.argument:vars.second", Assert.Single(result.Contributions).Id);
    }

    [Fact]
    public void MissingRequiredValuesStillFailWithoutAnOperationalContribution()
    {
        var row = new WorkflowRow("consumer", "Consumer", "Convert", "", [], Value: new("reference", Source: "vars.first"));
        Assert.Throws<InvalidDataException>(() => WorkflowBlock.Inputs(Typed(), row, new Dictionary<string, OperationalValue<JsonElement>>(), []));
    }

    [Fact]
    public void CancellationSelectionUsesStableIdsWhenThereAreNoFailures()
    {
        var other = new OperationalCancelled("other", new("run", "other"));
        foreach (var reverse in new[] { false, true })
        {
            OperationalInput[] inputs = [new("a", true, Cancelled), new("b", true, other)];
            var result = FunctionalInputs.Resolve(reverse ? inputs.Reverse() : inputs);
            Assert.Same(Cancelled, result.Value.Value);
            Assert.Equal(2, result.Contributions.Length);
        }
    }
}
