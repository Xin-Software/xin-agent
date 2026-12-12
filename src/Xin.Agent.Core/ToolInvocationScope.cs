namespace Xin.Agent.Core;

// Correlation only, never an admission or resource capability. The owner selects this
// from a settled model response before dispatching a governed tool operation.
internal sealed class ToolInvocationScope(string? approvalId) : IDisposable
{
    private static readonly AsyncLocal<string?> current = new();
    private readonly string? prior = Set(approvalId);
    private static string? Set(string? value) { var previous = current.Value; current.Value = value; return previous; }
    internal static string? ApprovalId => current.Value;
    public void Dispose() => current.Value = prior;
}
