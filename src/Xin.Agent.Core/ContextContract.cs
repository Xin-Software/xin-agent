using System.Text;
using System.Text.Json;

namespace Xin.Agent.Core;

/// <summary>The portable, caller-owned message contract. Context is data, never authority.</summary>
public static class ContextContract
{
    public const int MaximumBytes = 65536;
    public const int MaximumMessages = 128;
    public static JsonElement Schema { get; } = JsonSerializer.SerializeToElement(new { type = "context" });
    // This structural view supports ordinary property bindings. Semantic validation below
    // additionally checks content discriminators and call/result sequencing.
    public static JsonElement Structure { get; } = JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","properties":{"messages":{"type":"array","maxItems":128,"items":{
          "type":"object","properties":{
            "role":{"type":"string","enum":["system","user","assistant","tool"]},
            "content":{"type":"array","maxItems":32,"items":{"type":"object","properties":{
              "kind":{"type":"string","enum":["text","call","result","image"]},
              "text":{"type":"string"},"callId":{"type":"string","maxLength":128},
              "name":{"type":"string","maxLength":128},"arguments":{"type":"object"},
              "data":{"type":"string"},"mediaType":{"type":"string","enum":["image/png","image/jpeg","image/webp"]}
            },"required":["kind"],"additionalProperties":true}}
          },"required":["role","content"],"additionalProperties":false}
        }},"required":["messages"],"additionalProperties":false}
        """);

    public static void Validate(JsonElement context, bool allowPendingCalls = true)
    {
        if (context.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(context.GetRawText()) > MaximumBytes)
            throw ValueSchema.Error("context", "Expected a bounded Context object.");
        // The native context schema invokes this validator; compile the structural view
        // separately to avoid recursion. Its node validation uses the Context byte budget.
        ValueSchema.Compile(Structure).ValidateStructure(context);
        var pending = new HashSet<string>(StringComparer.Ordinal);
        var calls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in context.GetProperty("messages").EnumerateArray())
        {
            var role = message.GetProperty("role").GetString();
            if (pending.Count > 0 && role != "tool") throw ValueSchema.Error("context.messages", "Resolve outstanding calls before adding another message.");
            var contents = message.GetProperty("content");
            if (contents.GetArrayLength() == 0) throw ValueSchema.Error("context.content", "Empty message content.");
            foreach (var part in contents.EnumerateArray())
            {
                string[] fields = part.GetProperty("kind").GetString() switch
                {
                    "text" when role != "tool" => ["kind", "text"],
                    "call" when role == "assistant" => ["kind", "callId", "name", "arguments"],
                    "result" when role == "tool" => ["kind", "callId", "value"],
                    "image" when role == "user" => ["kind", "data", "mediaType"],
                    _ => throw ValueSchema.Error("context.content", "Unsupported content for message role.")
                };
                if (!fields.ToHashSet(StringComparer.Ordinal).SetEquals(part.EnumerateObject().Select(p => p.Name)))
                    throw ValueSchema.Error("context.content", "Invalid content fields.");
                switch (part.GetProperty("kind").GetString())
                {
                    case "call":
                        var id = part.GetProperty("callId").GetString()!;
                        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(part.GetProperty("name").GetString()) || !calls.Add(id))
                            throw ValueSchema.Error("context.callId", "Empty or duplicate call identity.");
                        pending.Add(id);
                        break;
                    case "result":
                        if (!pending.Remove(part.GetProperty("callId").GetString()!))
                            throw ValueSchema.Error("context.callId", "Result has no outstanding call.");
                        break;
                    case "image":
                        try { _ = Convert.FromBase64String(part.GetProperty("data").GetString()!); }
                        catch (FormatException) { throw ValueSchema.Error("context.data", "Expected base64 image bytes."); }
                        break;
                }
            }
        }
        if (!allowPendingCalls && pending.Count > 0) throw ValueSchema.Error("context", "Tool results are required before requesting inference.");
    }
}
