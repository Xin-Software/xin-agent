using System.Text.Json;

namespace Xin.Agent.Core;

public sealed class ProtectedValues
{
    private readonly HashSet<string> Values = new(StringComparer.Ordinal);
    public void Register(string? value)
    {
        if (!string.IsNullOrEmpty(value)) Values.Add(value);
    }

    internal string Redact(string value)
    {
        foreach (var secret in Values) value = value.Replace(secret, "[redacted]", StringComparison.Ordinal);
        return value;
    }

    // Redact decoded strings and keys before escaping them for display as JSON.
    internal object? Redact(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String: return Redact(value.GetString()!);
            case JsonValueKind.Array: return value.EnumerateArray().Select(Redact).ToArray();
            case JsonValueKind.Object:
                var fields = new Dictionary<string, object?>();
                foreach (var item in value.EnumerateObject()) fields[Redact(item.Name)] = Redact(item.Value);
                return fields;
            default: return value;
        }
    }

    public void Reject(string input)
    {
        if (Values.Any(secret => input.Contains(secret, StringComparison.Ordinal))) throw new ApiError(422, "credential_input_rejected");
    }
}
