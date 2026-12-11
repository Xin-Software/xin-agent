using System.Text.Json;
using Microsoft.Extensions.AI;
using Xin.Agent.AI;
using Xin.Agent.Core;
using Xunit;

namespace Xin.Agent.Tests;

public class ContextTests
{
    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);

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
