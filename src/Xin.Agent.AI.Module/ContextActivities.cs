using System.Text.Json;
using Elsa.Workflows;
using Microsoft.Extensions.AI;
using Xin.Agent.Core;
using Xin.Agent.Workflows;

namespace Xin.Agent.AI;

public static class ContextResults
{
    public static JsonElement Schema { get; } = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            context = ContextContract.Schema,
            response = new
            {
                type = "object",
                properties = new
                {
                    messages = ContextContract.Structure.GetProperty("properties").GetProperty("messages"),
                    text = new { type = "string" },
                    finishReason = new { type = new[] { "string", "null" } }
                },
                required = new[] { "messages", "text", "finishReason" },
                additionalProperties = false
            }
        },
        required = new[] { "context", "response" },
        additionalProperties = false
    });
}

[Elsa.Workflows.Attributes.Activity("Xin")]
public sealed class CreateContext : DynamicModuleActivity
{
    public override ValueTask<(string, string)> InvokeAsync(ActivityExecutionContext context, string input) =>
        ValueTask.FromResult((ContextMessages.Write([new(ChatRole.User, JsonSerializer.Deserialize<string>(input))]).GetRawText(), "done"));
}

[Elsa.Workflows.Attributes.Activity("Xin")]
public sealed class AppendContext : DynamicModuleActivity
{
    public static JsonElement InputSchema { get; } = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new { context = ContextContract.Schema, messages = ContextContract.Structure.GetProperty("properties").GetProperty("messages") },
        required = new[] { "context", "messages" },
        additionalProperties = false
    });
    public override ValueTask<(string, string)> InvokeAsync(ActivityExecutionContext context, string input)
    {
        var value = JsonSerializer.Deserialize<JsonElement>(input);
        var merged = JsonSerializer.SerializeToElement(new
        {
            messages = value.GetProperty("context").GetProperty("messages").EnumerateArray()
            .Concat(value.GetProperty("messages").EnumerateArray()).ToArray()
        });
        ContextContract.Validate(merged);
        return ValueTask.FromResult((merged.GetRawText(), "done"));
    }
}

[Elsa.Workflows.Attributes.Activity("Xin")]
public sealed class SelectContext : DynamicModuleActivity
{
    public static JsonElement InputSchema { get; } = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            context = ContextContract.Schema,
            indices = new { type = "array", maxItems = 128, items = new { type = "integer", minimum = 0, maximum = 127 } }
        },
        required = new[] { "context", "indices" },
        additionalProperties = false
    });
    public override ValueTask<(string, string)> InvokeAsync(ActivityExecutionContext context, string input)
    {
        var value = JsonSerializer.Deserialize<JsonElement>(input);
        var messages = value.GetProperty("context").GetProperty("messages").EnumerateArray().ToArray();
        var indices = value.GetProperty("indices").EnumerateArray().Select(i => i.GetInt32()).ToArray();
        if (indices.Any(i => i >= messages.Length) || !indices.SequenceEqual(indices.Distinct().Order()))
            throw ValueSchema.Error("indices", "Select existing message indices in their original order, without duplicates.");
        var result = JsonSerializer.SerializeToElement(new { messages = indices.Select(i => messages[i]).ToArray() });
        ContextContract.Validate(result);
        return ValueTask.FromResult((result.GetRawText(), "done"));
    }
}
