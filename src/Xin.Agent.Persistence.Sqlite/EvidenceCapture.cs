using System.Text.Json;
using Xin.Agent.Core;

namespace Xin.Agent.Persistence.Sqlite;

// Payload policy only: callers persist mandatory metadata/receipts independently.
// Future category selection belongs here, not in activity or accounting logic.
internal sealed record CapturedEvidence(string Availability, string? Body);
internal static class EvidenceCapture
{
    internal static CapturedEvidence Capture(bool enabled, ProtectedValues secrets, JsonElement? value)
    {
        if (!enabled) return new("notCaptured", null);
        if (value == null) return new("unavailable", null);
        var canonical = JsonSerializer.Serialize(value.Value, JsonSerializerOptions.Web);
        var body = JsonSerializer.Serialize(secrets.Redact(value.Value), JsonSerializerOptions.Web);
        if (System.Text.Encoding.UTF8.GetByteCount(body) > 65536) return new("truncated", null);
        return new(body == canonical ? "available" : "redacted", body);
    }
}
