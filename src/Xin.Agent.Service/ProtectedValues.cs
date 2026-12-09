namespace Xin.Agent.Service;

public static class ProtectedValues
{
    private static readonly HashSet<string> Values = new(StringComparer.Ordinal);
    public static void Register(string? value)
    {
        if (!string.IsNullOrEmpty(value)) Values.Add(value);
    }

    internal static string Redact(string value)
    {
        foreach (var secret in Values) value = value.Replace(secret, "[redacted]", StringComparison.Ordinal);
        return value;
    }

    internal static void Reject(string input)
    {
        if (Values.Any(secret => input.Contains(secret, StringComparison.Ordinal))) throw new ApiError(422, "credential_input_rejected");
    }
}
