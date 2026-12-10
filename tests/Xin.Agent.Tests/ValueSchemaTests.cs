using System.Text.Json;
using Xin.Agent.Core;
using Xunit;

namespace Xin.Agent.Tests;

public sealed class ValueSchemaTests
{
    private static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);
    private static ValueSchema Compile(string schema) => ValueSchema.Compile(Json(schema));

    [Theory]
    [InlineData("integer", "1", true)]
    [InlineData("number", "1", true)]
    [InlineData("integer", "1.5", false)]
    [InlineData("integer", "\"1\"", false)]
    [InlineData("boolean", "\"true\"", false)]
    [InlineData("string", "true", false)]
    [InlineData("integer", "9007199254740991", true)]
    [InlineData("number", "9007199254740992", false)]
    [InlineData("number", "0.1234567890123456789", false)]
    [InlineData("number", "1e-100", false)]
    [InlineData("number", "1.5", true)]
    public void PreservesWireTypes(string type, string value, bool valid)
    {
        var schema = Compile($$"""{"type":"{{type}}"}""");
        if (valid) schema.Validate(Json(value));
        else Assert.Throws<InvalidDataException>(() => schema.Validate(Json(value)));
    }

    [Theory]
    [InlineData("""{"type":"integer"}""", """{"type":"number"}""", true)]
    [InlineData("""{"type":"number"}""", """{"type":"integer"}""", false)]
    [InlineData("""{"type":"integer","minimum":1}""", """{"type":"number","minimum":0}""", true)]
    [InlineData("""{"type":"integer"}""", """{"type":"number","minimum":0}""", false)]
    [InlineData("""{"type":"string","enum":["a"]}""", """{"type":"string","enum":["a","b"]}""", true)]
    [InlineData("""{"type":["string","null"]}""", """{"type":"string"}""", false)]
    [InlineData("""{"type":"array","items":{"type":"integer"}}""", """{"type":"array","items":{"type":"number"}}""", true)]
    [InlineData("""{"type":"object","properties":{"x":{"type":"integer"}}}""", """{"type":"object","properties":{"x":{"type":"number"}},"required":["x"]}""", false)]
    [InlineData("""{"type":"object"}""", """{"type":"object","additionalProperties":false}""", false)]
    [InlineData("""{"type":"object"}""", """{"type":"object","properties":{"x":{"type":"number"}}}""", false)]
    public void CompatibilityIsDirectional(string source, string target, bool expected) =>
        Assert.Equal(expected, Compile(source).AssignableTo(Compile(target)));

    [Fact]
    public void ReferencesFreezeTheResolvedRevisionAndPreserveOptionalNull()
    {
        var definitions = new Dictionary<string, JsonElement> { ["global:Outcome"] = Json("""{"type":["boolean","null"]}""") };
        var request = Json("""{"type":"object","properties":{"x":{"$ref":"global:Outcome"}},"additionalProperties":false}""");
        var pinned = ValueSchema.Compile(request, definitions);
        definitions["global:Outcome"] = Json("""{"type":"string"}""");
        pinned.Validate(Json("""{"x":null}"""));
        pinned.Validate(Json("{}"));
        Assert.Null(pinned.Property("x"));
        Assert.Throws<InvalidDataException>(() => pinned.Validate(Json("""{"x":"true"}""")));
        Assert.Throws<InvalidDataException>(() => pinned.Validate(Json("""{"x":true,"x":false}""")));
        Assert.Throws<InvalidDataException>(() => ValueSchema.Compile(request, definitions).Validate(Json("""{"x":true}""")));
    }

    [Theory]
    [InlineData("""{"type":"string","pattern":"x*"}""")]
    [InlineData("""{"$ref":"https://schemas.invalid/test"}""")]
    [InlineData("""{"$ref":"local:unknown"}""")]
    [InlineData("""{"type":"string","type":"integer"}""")]
    [InlineData("""{"type":"array"}""")]
    [InlineData("""{"type":"integer","enum":["1"]}""")]
    public void UnsupportedSchemasFailClosed(string schema) =>
        Assert.Throws<InvalidDataException>(() => Compile(schema));

    [Fact]
    public void RecursionAndRepeatedExpansionAreBounded()
    {
        var reference = Json("""{"$ref":"local:Nested"}""");
        Assert.Throws<InvalidDataException>(() => ValueSchema.Compile(reference, new Dictionary<string, JsonElement> { ["local:Nested"] = reference }));
        var defs = new Dictionary<string, JsonElement> { ["local:0"] = Json("""{"type":"integer"}""") };
        for (int i = 1; i <= 8; i++)
            defs["local:" + i] = Json("""{"type":"object","properties":{"a":{"$ref":"local:N"},"b":{"$ref":"local:N"}}}""".Replace(":N", ":" + (i - 1)));
        Assert.Throws<InvalidDataException>(() => ValueSchema.Compile(defs["local:8"], defs));
    }
}
