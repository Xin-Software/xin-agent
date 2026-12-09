namespace Xin.Agent.Service;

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

    internal void Reject(string input)
    {
        if (Values.Any(secret => input.Contains(secret, StringComparison.Ordinal))) throw new ApiError(422, "credential_input_rejected");
    }
}
