using System.Text.Json;
using Xin.Agent.Core;
using Xunit;

namespace Xin.Agent.Tests;

public sealed class WorkflowConstructionTests
{
    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);
    private static ValueSchema Schema(string text) => ValueSchema.Compile(Json(text));

    [Fact]
    public void ArrayInputsKeepDeclaredOrderAndLogicalTypes()
    {
        var binding = new ValueBinding("array", Items: [new("reference", Source: "second"), new("literal", Json("0")), new("reference", Source: "first")]);
        var schema = Schema("""{"type":"array","items":{"type":"integer"},"maxItems":3}""");
        binding.Check(schema, _ => Schema("""{"type":"integer"}"""), "items");
        var result = binding.Resolve(key => Json(key == "first" ? "1" : "2"));
        Assert.Equal("[2,0,1]", result.GetRawText());
        schema.Validate(result);
        Assert.Equal(new[] { "second", "first" }, binding.Sources());
    }

    [Fact]
    public void ArrayConstructionRejectsIncompatibleAndExcessInputs()
    {
        var schema = Schema("""{"type":"array","items":{"type":"integer"},"maxItems":1}""");
        var text = new ValueBinding("array", Items: [new("literal", Json("\"1\""))]);
        Assert.Throws<InvalidDataException>(() => text.Check(schema, _ => throw new Exception(), "items"));
        var excess = new ValueBinding("array", Items: [new("literal", Json("1")), new("literal", Json("2"))]);
        Assert.Throws<InvalidDataException>(() => excess.Check(schema, _ => throw new Exception(), "items"));
        var empty = new ValueBinding("array", Items: []);
        empty.Check(schema, _ => throw new Exception(), "items");
        Assert.Equal("[]", empty.Resolve(_ => throw new Exception()).GetRawText());
    }

    [Fact]
    public void ObjectConstructionPreservesAbsenceNullFalseAndZero()
    {
        var schema = Schema("""{"type":"object","properties":{"optional":{"type":"string"},"empty":{"type":"null"},"flag":{"type":"boolean"},"count":{"type":"integer"}},"required":["empty","flag","count"],"additionalProperties":false}""");
        var binding = new ValueBinding("object", Properties: new()
        {
            ["empty"] = new("literal", Json("null")),
            ["flag"] = new("literal", Json("false")),
            ["count"] = new("literal", Json("0"))
        });
        binding.Check(schema, _ => throw new Exception(), "object");
        var result = binding.Resolve(_ => throw new Exception());
        Assert.False(result.TryGetProperty("optional", out _));
        Assert.Equal(JsonValueKind.Null, result.GetProperty("empty").ValueKind);
        Assert.False(result.GetProperty("flag").GetBoolean());
        Assert.Equal(0, result.GetProperty("count").GetInt32());
        schema.Validate(result);
    }

    [Fact]
    public void OptionalConstructionInputsOmitAbsenceWithoutConvertingNull()
    {
        var source = Schema("""{"type":"object","properties":{"name":{"type":["string","null"]}},"additionalProperties":false}""");
        var schema = Schema("""{"type":"array","items":{"type":["string","null"]}}""");
        var optional = new ValueBinding("optional", Source: "source", Property: "name");
        var binding = new ValueBinding("array", Items: [new("literal", Json("\"first\"")), optional]);
        binding.Check(schema, _ => source, "array");
        Assert.Equal("[\"first\"]", binding.Resolve(_ => Json("{}")).GetRawText());
        Assert.Equal("[\"first\",null]", binding.Resolve(_ => Json("""{"name":null}""")).GetRawText());
        Assert.Equal("[\"first\",\"last\"]", binding.Resolve(_ => Json("""{"name":"last"}""")).GetRawText());
        var nonnullable = Schema("""{"type":"array","items":{"type":"string"}}""");
        Assert.Throws<InvalidDataException>(() => binding.Check(nonnullable, _ => source, "array"));
        Assert.Throws<InvalidDataException>(() => optional.Check(Schema("""{"type":["string","null"]}"""), _ => source, "standalone"));
        var required = Schema("""{"type":"object","properties":{"name":{"type":["string","null"]}},"required":["name"],"additionalProperties":false}""");
        var obj = new ValueBinding("object", Properties: new() { ["name"] = optional });
        Assert.Throws<InvalidDataException>(() => obj.Check(required, _ => source, "object"));
        obj.Check(source, _ => source, "object");
        Assert.Equal("{}", obj.Resolve(_ => Json("{}")).GetRawText());
    }

    [Fact]
    public void TrustedArgumentsFreezeAfterDynamicSelectionWithoutCrossToolLeakage()
    {
        var row = new WorkflowRow("agent", "Managed Agent", "Managed Agent", "", [], Tools: ["first", "second"],
            ToolArguments: new()
            {
                ["first"] = new() { ["policy"] = new("reference", Source: "vars.session.policy") },
                ["second"] = new() { ["workspace"] = new("reference", Source: "vars.session.workspace") }
            }, InferenceSettings: new() { ["tools"] = new("literal", Json("[\"first\"]")) });
        var graph = new WorkflowDesign("freeze", "Freeze", "agent", [row], Data: new(2,
            [new("policy", "session", Json("""{"type":"boolean"}""")), new("workspace", "session", Json("""{"type":"string"}"""))]));
        var typed = new TypedWorkflow(graph, new Catalog());
        // Excluded tool's uninitialised workspace must not be read.
        var configured = typed.ConfigureOperational(row, key => key == "vars.session.policy" ? new Successful<JsonElement>(Json("true")) : throw new KeyNotFoundException(key));
        Assert.Equal(new[] { "first" }, configured.Tools);
        Assert.Null(configured.ArgumentsFor("second"));
        Assert.True(typed.ResolveValue(configured.ArgumentsFor("first")!["policy"], _ => new Successful<JsonElement>(Json("false"))).GetBoolean());
        var restored = JsonSerializer.Deserialize<WorkflowRow>(JsonSerializer.Serialize(configured))!;
        Assert.True(typed.ResolveValue(restored.ArgumentsFor("first")!["policy"], _ => throw new Exception("Frozen literals must not read memory")).GetBoolean());
        Assert.Equal("reference", row.ArgumentsFor("first")!["policy"].Kind);
    }

    [Theory]
    [InlineData("Construct Object", "object", "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}")]
    [InlineData("Construct Array", "array", "{\"type\":\"array\",\"items\":{\"type\":\"string\"}}")]
    [InlineData("Format text", "template", "{\"type\":\"string\"}")]
    [InlineData("Convert", "convert", "{\"type\":\"integer\"}")]
    [InlineData("Fallback", "coalesce", "{\"type\":\"string\"}")]
    public void DataActivitiesExposeTheirDeclaredContract(string kind, string mode, string contract)
    {
        var catalog = new Catalog();
        catalog.RegisterActivity(new(kind, [], ["done"], [], [], NativeType: "Test.Data"));
        catalog.RegisterActivity(new("Workflow Input", [], ["done"], [], [], NativeType: "Test.Input"));
        catalog.RegisterActivity(new("Return", [], ["done"], [], [], NativeType: "Test.Return"));
        var row = new WorkflowRow("value", "Value", kind, "", [new("done", "Done", "ret")], ResponseSchema: kind == "Format text" ? null : Json(contract));
        var graph = new WorkflowDesign("construction", "Construction", "entry", [row,
            new("entry", "Input", "Workflow Input", "", [new("done", "Continue", "value")]),
            new("ret", "Return", "Return", "", [new("done", "Done", "$finish")], Value: new("reference", Source: "ports.value.done"), Outcome: "done")],
            Callable: new("Construct", new("schema", Contract: Json("""{"type":"null"}""")), [], [new("done", "Done", Json(contract))]),
            Data: new(2, []), Scheduling: "explicit");
        var typed = new TypedWorkflow(graph, catalog);
        Assert.True(typed.Output(row).AssignableTo(ValueSchema.Compile(Json(contract))));
        Assert.Equal(typed.Output(row).Type, typed.Input(row)!.Type);
        var invalid = row with { Value = new("literal", Json("null")) };
        Assert.Contains((graph with { Rows = [invalid, .. graph.Rows.Skip(1)] }).Check(catalog), finding => finding.Contains(mode));
    }
}
