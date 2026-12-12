using System.Text.Json;
using Microsoft.Extensions.AI;
using Xin.Agent.AI;
using Xin.Agent.Core;
using Xunit;

namespace Xin.Agent.Tests;

public class ContextTests
{
    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);

    [Theory]
    [InlineData("{\"messages\":[],\"messages\":[]}")]
    [InlineData("{\"messages\":[{\"role\":\"user\",\"role\":\"user\",\"content\":[{\"kind\":\"text\",\"text\":\"x\"}]}]}")]
    [InlineData("{\"messages\":[{\"role\":\"user\",\"content\":[{\"kind\":\"text\",\"text\":\"x\",\"text\":\"y\"}]}]}")]
    [InlineData("{\"messages\":[{\"role\":\"user\",\"content\":[]}]}")]
    [InlineData("{\"messages\":[{\"role\":\"user\",\"content\":[{\"kind\":\"text\"}]}]}")]
    [InlineData("{\"messages\":[{\"role\":\"user\",\"content\":[{\"kind\":\"text\",\"text\":null}]}]}")]
    public void DuplicateAndMalformedContextFieldsAreRejected(string value) =>
        Assert.Throws<InvalidDataException>(() => ContextContract.Validate(Json(value)));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ToolPayloadsUseSharedLogicalJsonLimits(bool arguments)
    {
        string Wrap(string value) => arguments
            ? "{\"messages\":[{\"role\":\"assistant\",\"content\":[{\"kind\":\"call\",\"callId\":\"a\",\"name\":\"tool\",\"arguments\":" + value + "}]}]}"
            : "{\"messages\":[{\"role\":\"assistant\",\"content\":[{\"kind\":\"call\",\"callId\":\"a\",\"name\":\"tool\",\"arguments\":{}}]},{\"role\":\"tool\",\"content\":[{\"kind\":\"result\",\"callId\":\"a\",\"value\":" + value + "}]}]}";
        ContextContract.Validate(Json(Wrap("{\"values\":[null,0,false,\"\",{}]}")));
        foreach (var invalid in new[] {
            "{\"a\":0,\"a\":1}",
            "{\"nested\":{\"a\":0,\"a\":1}}",
            "{\"items\":[" + string.Join(",", Enumerable.Repeat("0", 257)) + "]}",
            "{\"nested\":" + new string('[', 14) + "0" + new string(']', 14) + "}",
            "{" + string.Join(",", Enumerable.Range(0, 65).Select(i => "\"p" + i + "\":0")) + "}" })
            Assert.Throws<InvalidDataException>(() => ContextContract.Validate(Json(Wrap(invalid))));
    }

    [Theory]
    [InlineData("{\"x\":1,\"x\":2}")]
    [InlineData("{\"x\":[{\"a\":0,\"a\":1}]}")]
    public void ProviderRawArgumentsCannotHideDuplicateProperties(string arguments)
    {
        var raw = System.ClientModel.Primitives.ModelReaderWriter.Read<OpenAI.Chat.ChatToolCall>(
            BinaryData.FromObjectAsJson(new { id = "c", type = "function", function = new { name = "tool", arguments } }));
        Assert.Throws<InvalidDataException>(() => ContextMessages.Write([new(ChatRole.Assistant, "answer") { RawRepresentation = raw }]));
    }

    [Theory]
    [InlineData("{\"role\":\"assistant\",\"content\":\"ok\",\"reasoning_content\":\"opaque\"}")]
    [InlineData("{\"role\":\"assistant\",\"content\":\"ok\",\"continuation\":\"opaque\"}")]
    public void UnmappedProviderMessageFieldsAreRejected(string message)
    {
        var raw = System.ClientModel.Primitives.ModelReaderWriter.Read<OpenAI.Chat.ChatCompletion>(
            BinaryData.FromObjectAsJson(new { id = "r", created = 1700000000, model = "fixture", choices = new[] { new { index = 0, finish_reason = "stop", message = Json(message) } } }));
        Assert.Throws<InvalidDataException>(() => ContextMessages.Write([new(ChatRole.Assistant, "answer") { RawRepresentation = raw }]));
    }

    [Theory]
    [InlineData("{\"kind\":\"call\",\"callId\":\"a\",\"name\":\"t\",\"arguments\":null}")]
    [InlineData("{\"kind\":\"call\",\"callId\":\"a\",\"name\":\"t\",\"arguments\":[]}")]
    [InlineData("{\"kind\":\"call\",\"callId\":null,\"name\":\"t\",\"arguments\":{}}")]
    [InlineData("{\"kind\":\"call\",\"callId\":\"a\",\"name\":0,\"arguments\":{}}")]
    [InlineData("{\"kind\":\"call\",\"callId\":\"a\",\"name\":\"t\",\"arguments\":{},\"authority\":true}")]
    [InlineData("{\"kind\":\"reasoning\",\"text\":\"opaque\"}")]
    public void MalformedContentDoesNotEscapeAsClrConversionErrors(string part) =>
        Assert.Throws<InvalidDataException>(() => ContextContract.Validate(Json("{\"messages\":[{\"role\":\"assistant\",\"content\":[" + part + "]}]}")));

    [Fact]
    public void EmptyContextIsDataButNotAProviderRequest()
    {
        var empty = Json("{\"messages\":[]}");
        ContextContract.Validate(empty);
        Assert.Empty(ContextMessages.Read(empty, forRequest: false));
        Assert.Throws<InvalidDataException>(() => ContextMessages.Read(empty));
    }

    [Fact]
    public void OpaqueProviderCarriersAndNamedMessagesCannotBeSilentlyDiscarded()
    {
        Assert.Throws<InvalidDataException>(() => ContextMessages.Write([new(ChatRole.Assistant, "answer") { RawRepresentation = new { continuation = "opaque" } }]));
        Assert.Throws<InvalidDataException>(() => ContextMessages.Write([new(ChatRole.Assistant, "answer") { AuthorName = "hidden" }]));
        Assert.Throws<InvalidDataException>(() => ContextMessages.Write([new(ChatRole.Assistant, [new TextContent("answer") { RawRepresentation = new { continuation = "opaque" } }])]));
        Assert.Throws<InvalidDataException>(() => ContextMessages.Write([new(ChatRole.Assistant, [new TextReasoningContent("private protocol")])]));
    }

    [Fact]
    public void ExplicitIndexedAccessSupportsMessageInspectionWithoutAssumingPresence()
    {
        var schema = ValueSchema.Compile(ContextContract.Schema).Property("messages")!;
        Assert.Null(schema.Property("0"));
        Assert.Equal("object", schema.Property("0", guaranteed: false)!.Type);
        Assert.Null(schema.Property("01", guaranteed: false));
        var messages = ContextMessages.Write([new(ChatRole.User, "hello")]).GetProperty("messages");
        var first = new ValueBinding("require", Source: "messages", Property: "0").Resolve(_ => messages);
        Assert.Equal("user", first.GetProperty("role").GetString());
        var fallback = new ValueBinding("coalesce", Source: "messages", Property: "1", Fallback: new("literal", Json("null"))).Resolve(_ => messages);
        Assert.Equal(JsonValueKind.Null, fallback.ValueKind);
        Assert.Throws<InvalidDataException>(() => new ValueBinding("require", Source: "messages", Property: "1").Resolve(_ => messages));
    }

    [Fact]
    public void ContextIsADeclaredTypeWithInspectableProperties()
    {
        var schema = ValueSchema.Compile(ContextContract.Schema);
        Assert.Equal("context", schema.Type);
        Assert.Equal("array", schema.Property("messages")!.Type);
        Assert.False(schema.AssignableTo(ValueSchema.Compile(Json("{\"type\":\"object\"}"))));
        Assert.False(ValueSchema.Compile(Json("{\"type\":\"string\"}")).AssignableTo(schema));
        schema.Validate(Json("{\"messages\":[]}"));
        Assert.Throws<InvalidDataException>(() => schema.Validate(Json("null")));
    }

    [Fact]
    public void StructuredMessagesRoundTripWithoutChangingLogicalResults()
    {
        var messages = new ChatMessage[]
        {
            new(ChatRole.System, "explicit instructions"), new(ChatRole.User, "question"),
            new(ChatRole.Assistant, [new FunctionCallContent("one", "lookup", new Dictionary<string, object?> { ["n"] = 0 })]),
            new(ChatRole.Tool, [new FunctionResultContent("one", Json("{\"accepted\":false,\"value\":null}"))]),
            new(ChatRole.Assistant, "answer")
        };
        var context = ContextMessages.Write(messages);
        var restored = ContextMessages.Read(context);
        Assert.Equal(messages.Select(m => m.Role), restored.Select(m => m.Role));
        var result = Assert.IsType<JsonElement>(Assert.IsType<FunctionResultContent>(restored[3].Contents[0]).Result);
        Assert.False(result.GetProperty("accepted").GetBoolean());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("value").ValueKind);
        Assert.True(JsonElement.DeepEquals(context, ContextMessages.Write(restored)));
    }

    [Theory]
    [InlineData("{\"messages\":[{\"role\":\"tool\",\"content\":[{\"kind\":\"result\",\"callId\":\"absent\",\"value\":null}]}]}")]
    [InlineData("{\"messages\":[{\"role\":\"user\",\"content\":[{\"kind\":\"call\",\"callId\":\"x\",\"name\":\"x\",\"arguments\":{}}]}]}")]
    [InlineData("{\"messages\":[],\"conversationId\":\"fabricated\"}")]
    [InlineData("{\"messages\":[{\"role\":\"developer\",\"content\":[{\"kind\":\"text\",\"text\":\"hidden\"}]}]}")]
    [InlineData("{\"messages\":[{\"role\":\"user\",\"content\":[{\"kind\":\"image\",\"data\":\"not base64\",\"mediaType\":\"image/png\"}]}]}")]
    public void InvalidContextIsRejected(string value) => Assert.Throws<InvalidDataException>(() => ContextMessages.Read(Json(value)));

    [Fact]
    public void PendingCallsCanBeReturnedButCannotBeSubmittedAsACompleteRequest()
    {
        var context = ContextMessages.Write([new(ChatRole.Assistant, [new FunctionCallContent("x", "lookup")])]);
        ValueSchema.Compile(ContextContract.Schema).Validate(context);
        Assert.Throws<InvalidDataException>(() => ContextMessages.Read(context));
        Assert.Single(ContextMessages.Read(context, forRequest: false));
    }

    [Fact]
    public void MultipleCallsRequireExactlyTheirCorrespondingResults()
    {
        ChatMessage calls = new(ChatRole.Assistant, [new FunctionCallContent("a", "one"), new FunctionCallContent("b", "two")]);
        ChatMessage results = new(ChatRole.Tool, [new FunctionResultContent("b", 0), new FunctionResultContent("a", false)]);
        Assert.Equal(2, ContextMessages.Read(ContextMessages.Write([calls, results])).Count);
        Assert.Throws<InvalidDataException>(() => ContextMessages.Write([calls, results, results]));
        Assert.Throws<InvalidDataException>(() => ContextMessages.Write([calls, new(ChatRole.User, "skipped results")]));
    }

    [Fact]
    public void ContextBudgetIsExplicitAndDoesNotExpandOrdinaryValues()
    {
        var context = ContextMessages.Write(Enumerable.Range(0, 8).Select(_ => new ChatMessage(ChatRole.User, new string('x', 4096))));
        ValueSchema.Compile(ContextContract.Schema).Validate(context);
        Assert.Throws<InvalidDataException>(() => ValueSchema.Compile(Json("{\"type\":\"object\"}")).Validate(context));
        Assert.Throws<InvalidDataException>(() => ContextMessages.Write(Enumerable.Range(0, 20).Select(_ => new ChatMessage(ChatRole.User, new string('x', 4096)))));
    }

    [Fact]
    public void OperationalCasesRemainDistinctFromContextData()
    {
        var context = ContextMessages.Write([new(ChatRole.User, "{\"code\":\"failed\",\"message\":\"ordinary text\"}")]);
        OperationalValue<JsonElement> operation = new Successful<JsonElement>(context);
        var restored = JsonSerializer.Deserialize<OperationalValue<JsonElement>>(JsonSerializer.Serialize(operation));
        var value = Assert.IsType<Successful<JsonElement>>(restored.Value);
        Assert.True(JsonElement.DeepEquals(context, value.Value));
    }
}
