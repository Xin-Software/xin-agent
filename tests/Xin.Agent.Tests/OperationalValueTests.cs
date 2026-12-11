using Elsa.Extensions;
using Elsa.Workflows;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Xin.Agent.Core;
using Xunit;

namespace Xin.Agent.Tests;

public sealed class OperationalValueTests
{
    private static T RoundTrip<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, WorkflowDesign.Json), WorkflowDesign.Json)!;

    [Theory]
    [InlineData("null")]
    [InlineData("0")]
    [InlineData("false")]
    [InlineData("\"\"")]
    [InlineData("\"{\\\"code\\\":\\\"failure\\\"}\"")]
    [InlineData("[1,true,null]")]
    [InlineData("{\"code\":\"tool_failed\",\"message\":\"Application value\"}")]
    public void SuccessfulJsonValuesKeepTheirLogicalValue(string json)
    {
        OperationalValue<JsonElement> value = new Successful<JsonElement>(JsonSerializer.Deserialize<JsonElement>(json));
        var restored = RoundTrip(value);
        Assert.True(restored is Successful<JsonElement>);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(json), ((Successful<JsonElement>)restored.Value!).Value));
    }

    [Fact]
    public void SuccessfulFailureAndOperationalFailureAreDifferentCases()
    {
        var failure = new OperationalFailure("original", "Safe message", new("run", "visit"));
        OperationalValue<OperationalFailure> success = new Successful<OperationalFailure>(failure);
        OperationalValue<OperationalFailure> failed = failure;
        Assert.True(RoundTrip(success) is Successful<OperationalFailure>);
        Assert.Equal(failure, Assert.IsType<OperationalFailure>(RoundTrip(failed).Value));
        Assert.NotEqual(JsonSerializer.Serialize(success), JsonSerializer.Serialize(failed));
        OperationalValue<string?> nullable = new Successful<string?>(null);
        Assert.Null(Assert.IsType<Successful<string?>>(RoundTrip(nullable).Value).Value);
    }

    [Fact]
    public void CancellationRetainsSourceAndEvidence()
    {
        var cancellation = new OperationalCancelled("race", new("run", "visit"));
        OperationalValue<int> value = cancellation;
        Assert.Equal(cancellation, Assert.IsType<OperationalCancelled>(RoundTrip(value).Value));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"version\":2,\"case\":\"success\",\"payload\":0}")]
    [InlineData("{\"version\":1,\"case\":\"unknown\",\"payload\":0}")]
    [InlineData("{\"version\":1,\"case\":\"success\",\"case\":\"failure\",\"payload\":0}")]
    [InlineData("{\"version\":1,\"case\":\"failure\",\"payload\":null}")]
    [InlineData("{\"version\":1,\"case\":\"failure\",\"payload\":{}}")]
    [InlineData("{\"version\":1,\"case\":\"cancelled\",\"payload\":{}}")]
    public void InvalidInternalEnvelopesCannotBecomeSuccessfulValues(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OperationalValue<int>>(json, WorkflowDesign.Json));

    [Fact]
    public void DefaultUnionIsMissingNotSuccessfulNullOrZero() =>
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(default(OperationalValue<int>)));

    [Fact]
    public async Task FailureAndCancellationBypassLogicAndPreserveOriginalEvidence()
    {
        var failure = new OperationalFailure("conversion", "Cannot convert", new("run", "visit"));
        OperationalValue<int> failed = failure;
        static ValueTask<OperationalValue<string>> Forbidden(int _) => throw new Exception("Must not dispatch");
        var first = await FunctionalBinding.Bind(failed, Forbidden);
        var second = await FunctionalBinding.Bind<string, bool>(first, _ => throw new Exception("Must not dispatch"));
        Assert.Same(failure, second.Value);
        var cancellation = new OperationalCancelled("source", new("run", "visit"));
        var cancelled = await FunctionalBinding.Bind<int, string>(cancellation, Forbidden, _ => throw new Exception("Cannot recover cancellation"));
        Assert.Same(cancellation, cancelled.Value);
    }

    [Fact]
    public async Task ExplicitRecoveryCanReturnSuccessAndFaultsAreNotSwallowed()
    {
        OperationalValue<int> failed = new OperationalFailure("failed", "Safe message");
        var recovered = await FunctionalBinding.Bind<int, string>(failed, _ => throw new Exception(),
            _ => ValueTask.FromResult<OperationalValue<string>>(new Successful<string>("recovered")));
        Assert.Equal("recovered", Assert.IsType<Successful<string>>(recovered.Value).Value);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await FunctionalBinding.Bind<int, string>(
            new Successful<int>(0), _ => throw new InvalidOperationException("integrity fault")));
    }
    [Fact]
    public void MultipleInputsAreDeterministicAndRetainEveryUnsuccessfulContribution()
    {
        var first = new OperationalFailure("first", "First", new("run", "a"));
        var second = new OperationalFailure("second", "Second", new("run", "b"));
        var cancelled = new OperationalCancelled("source", new("run", "c"));
        OperationalInput[] inputs = [new("b", true, second), new("a", true, first), new("c", true, cancelled)];
        foreach (var ordered in new[] { inputs, inputs.Reverse().ToArray() })
        {
            var result = FunctionalInputs.Resolve(ordered);
            Assert.Same(cancelled, result.Value.Value);
            Assert.Equal(new[] { "a", "b", "c" }, result.Contributions.Select(input => input.Id));
        }
        Assert.Same(first, FunctionalInputs.Resolve(inputs.Take(2)).Value.Value);
    }

    [Fact]
    public void MissingOptionalInputIsOmittedButNullAndDefaultValuesArePresent()
    {
        OperationalInput[] inputs = [new("absent", false, null),
            new("null", true, new Successful<JsonElement>(JsonSerializer.SerializeToElement<object?>(null))),
            new("zero", true, new Successful<JsonElement>(JsonSerializer.SerializeToElement(0))),
            new("false", true, new Successful<JsonElement>(JsonSerializer.SerializeToElement(false)))];
        var result = FunctionalInputs.Resolve(inputs);
        var values = Assert.IsType<Successful<IReadOnlyDictionary<string, JsonElement>>>(result.Value.Value).Value;
        Assert.False(values.ContainsKey("absent"));
        Assert.Equal(JsonValueKind.Null, values["null"].ValueKind);
        Assert.Equal(0, values["zero"].GetInt32());
        Assert.False(values["false"].GetBoolean());
        Assert.Throws<InvalidDataException>(() => FunctionalInputs.Resolve([new("required", true, null)]));
        Assert.Throws<InvalidDataException>(() => FunctionalInputs.Resolve([new("unset", false, default(OperationalValue<JsonElement>))]));
    }

    [Theory]
    [InlineData("safe")]
    [InlineData("has")]
    [InlineData("require")]
    [InlineData("optional")]
    [InlineData("coalesce")]
    public void PropertyBindingsPropagateFailuresWithoutPropertyAccessOrFallback(string kind)
    {
        var failure = new OperationalFailure("original", "Original message", new("run", "visit"));
        var binding = new ValueBinding(kind, Source: "upstream", Property: "missing",
            Fallback: kind == "coalesce" ? new("reference", Source: "fallback") : null);
        var result = binding.ResolveOperational(key => key == "upstream" ? failure : throw new Exception("Fallback must not recover failure"));
        Assert.Same(failure, result.Value);
    }

    [Fact]
    public void CompositeBindingsPropagateOperationalCasesInsteadOfSerialisingThem()
    {
        var failure = new OperationalFailure("original", "Original message");
        var cancelled = new OperationalCancelled("source", new("run", "visit"));
        var objectBinding = new ValueBinding("object", Properties: new()
        {
            ["b"] = new("reference", Source: "failure"),
            ["a"] = new("reference", Source: "cancelled")
        });
        var result = objectBinding.ResolveOperational(key => key == "failure" ? failure : cancelled);
        Assert.Same(cancelled, result.Value);
        var template = new ValueBinding("template", JsonSerializer.SerializeToElement("Value: {{upstream}}"));
        Assert.Same(failure, template.ResolveOperational(_ => failure).Value);
        var convert = new ValueBinding("convert", From: new("reference", Source: "upstream"), To: "integer");
        Assert.Same(failure, convert.ResolveOperational(_ => failure).Value);
        var array = new ValueBinding("array", Items: [new("reference", Source: "upstream")]);
        Assert.Same(cancelled, array.ResolveOperational(_ => cancelled).Value);
    }

    [Fact]
    public void CoalesceOnlyEvaluatesFallbackForMissingOrNullSuccessfulValues()
    {
        var binding = new ValueBinding("coalesce", Source: "parent", Property: "value", Fallback: new("reference", Source: "fallback"));
        var value = binding.ResolveOperational(key => key == "parent"
            ? new Successful<JsonElement>(JsonSerializer.Deserialize<JsonElement>("{\"value\":0}"))
            : throw new Exception("Unused fallback"));
        Assert.Equal(0, Assert.IsType<Successful<JsonElement>>(value.Value).Value.GetInt32());
        var failure = new OperationalFailure("fallback", "Fallback failed");
        Assert.Same(failure, binding.ResolveOperational(key => key == "parent"
            ? new Successful<JsonElement>(JsonSerializer.Deserialize<JsonElement>("{}")) : failure).Value);
    }

    [Fact]
    public void NativeElsaPayloadSerializerRetainsInternalCaseDiscrimination()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var module = services.CreateModule();
        module.UseWorkflows();
        module.Apply();
        using var provider = services.BuildServiceProvider();
        var serializer = provider.GetRequiredService<IPayloadSerializer>();
        OperationalValue<JsonElement>[] cases = [
            new Successful<JsonElement>(JsonSerializer.Deserialize<JsonElement>("null")),
            new Successful<JsonElement>(JsonSerializer.Deserialize<JsonElement>("{\"code\":\"application\",\"message\":\"Not an operational failure\"}")),
            new OperationalFailure("failure", "Safe message", new("run", "visit")),
            new OperationalCancelled("source", new("run", "visit"))];
        foreach (var value in cases)
        {
            // String-valued native checkpoint properties are the currently qualified store.
            var checkpoint = JsonSerializer.Serialize(new Dictionary<string, OperationalValue<JsonElement>> { ["port"] = value }, WorkflowDesign.Json);
            var restoredCheckpoint = serializer.Deserialize<string>(serializer.Serialize(checkpoint));
            var restored = JsonSerializer.Deserialize<Dictionary<string, OperationalValue<JsonElement>>>(restoredCheckpoint, WorkflowDesign.Json)!["port"];
            Assert.Equal(value.Value!.GetType(), restored.Value!.GetType());
            Assert.Equal(checkpoint, JsonSerializer.Serialize(new Dictionary<string, OperationalValue<JsonElement>> { ["port"] = restored }, WorkflowDesign.Json));
        }
    }

    [Fact]
    public void TypedPropertyReferencePropagatesOperationalCasesBeforeSchemaValidation()
    {
        var schema = JsonSerializer.Deserialize<JsonElement>("{\"type\":\"object\",\"properties\":{\"count\":{\"type\":\"integer\"}},\"required\":[\"count\"],\"additionalProperties\":false}");
        var graph = new WorkflowDesign("test", "Test", "start", [], Data: new(2, [new("value", "run", schema)]));
        var typed = new TypedWorkflow(graph, new Catalog());
        var failure = new OperationalFailure("upstream", "Original failure");
        var binding = new ValueBinding("reference", Source: "vars.value.count");
        Assert.Same(failure, typed.ResolveOperational(binding, new Dictionary<string, OperationalValue<JsonElement>> { ["vars.value"] = failure }).Value);
        var value = typed.ResolveOperational(binding, new Dictionary<string, OperationalValue<JsonElement>>
        {
            ["vars.value"] = new Successful<JsonElement>(JsonSerializer.Deserialize<JsonElement>("{\"count\":42}"))
        });
        Assert.Equal(42, Assert.IsType<Successful<JsonElement>>(value.Value).Value.GetInt32());
        Assert.Throws<InvalidDataException>(() => typed.ResolveOperational(binding, new Dictionary<string, OperationalValue<JsonElement>>()));
    }

    [Fact]
    public void NestedBindingsRetainAllUnsuccessfulEvidenceAndDoNotInspectUnusedFallbacks()
    {
        var schema = JsonSerializer.Deserialize<JsonElement>("{\"type\":\"integer\"}");
        var graph = new WorkflowDesign("test", "Test", "start", [], Data: new(2,
            [new("first", "run", schema), new("second", "run", schema)]));
        var typed = new TypedWorkflow(graph, new Catalog());
        var first = new OperationalFailure("first", "First failure", new("run", "first-visit"));
        var second = new OperationalCancelled("cancel", new("run", "second-visit"));
        var binding = new ValueBinding("object", Properties: new()
        {
            ["array"] = new("array", Items: [new("reference", Source: "vars.second")]),
            ["object"] = new("object", Properties: new() { ["value"] = new("reference", Source: "vars.first") })
        });
        var observed = new Dictionary<string, OperationalValue<JsonElement>>();
        var result = typed.ResolveOperational(binding, new Dictionary<string, OperationalValue<JsonElement>>
        {
            ["vars.first"] = first,
            ["vars.second"] = second
        }, (source, value) => observed.Add(source, value));
        Assert.Same(second, result.Value);
        Assert.Same(first, observed["vars.first"].Value);
        Assert.Same(second, observed["vars.second"].Value);
        Assert.Equal(2, observed.Count);
    }

}
