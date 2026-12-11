using System.Text.Json;
using Microsoft.Extensions.AI;
using Xin.Agent.Core;

namespace Xin.Agent.AI;

// The only Context/provider-message conversion boundary. No history, instructions,
// session identifiers, RawRepresentation or AdditionalProperties are inferred here.
public static class ContextMessages
{
    public static IReadOnlyList<ChatMessage> Read(JsonElement value, bool forRequest = true)
    {
        ContextContract.Validate(value, allowPendingCalls: !forRequest);
        return value.GetProperty("messages").EnumerateArray().Select(message =>
            new ChatMessage(new ChatRole(message.GetProperty("role").GetString()!),
                message.GetProperty("content").EnumerateArray().Select(ReadContent).ToList())).ToArray();
    }

    private static AIContent ReadContent(JsonElement part) => part.GetProperty("kind").GetString() switch
    {
        "text" => new TextContent(part.GetProperty("text").GetString()),
        "call" => new FunctionCallContent(part.GetProperty("callId").GetString()!, part.GetProperty("name").GetString()!,
            part.GetProperty("arguments").Deserialize<Dictionary<string, object?>>()),
        "result" => new FunctionResultContent(part.GetProperty("callId").GetString()!, part.GetProperty("value").Clone()),
        "image" => new DataContent(Convert.FromBase64String(part.GetProperty("data").GetString()!), part.GetProperty("mediaType").GetString()!),
        _ => throw new InvalidDataException("unsupported_context_content")
    };

    public static JsonElement Write(IEnumerable<ChatMessage> messages)
    {
        var source = messages.ToArray();
        if (source.Any(m => m.AdditionalProperties is { Count: > 0 } || m.Contents.Any(p => p.AdditionalProperties is { Count: > 0 } || p.Annotations is { Count: > 0 } || p is FunctionCallContent { InformationalOnly: true } or FunctionCallContent { Exception: not null })))
            throw ValueSchema.Error("context", "Unsupported provider metadata cannot be discarded from caller-owned Context.");
        var result = JsonSerializer.SerializeToElement(new
        {
            messages = source.Select(message => new
            {
                role = message.Role.Value,
                content = message.Contents.Select(WriteContent).ToArray()
            }).ToArray()
        });
        ContextContract.Validate(result);
        return result;
    }

    private static object WriteContent(AIContent part) => part switch
    {
        TextContent text => new { kind = "text", text = text.Text },
        FunctionCallContent call => new { kind = "call", callId = call.CallId, name = call.Name, arguments = call.Arguments ?? new Dictionary<string, object?>() },
        FunctionResultContent result => new { kind = "result", callId = result.CallId, value = result.Result },
        DataContent data when data.MediaType is "image/png" or "image/jpeg" or "image/webp" => new { kind = "image", data = Convert.ToBase64String(data.Data.Span), mediaType = data.MediaType },
        _ => throw ValueSchema.Error("context", "Unsupported provider content.")
    };
}
