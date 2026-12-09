namespace Xin.Agent.Service;

public sealed record RunSession(string SessionId, string Workflow, long Revision, ModelChoice? ModelProfile = null, string? WorkflowVersion = null)
{
    public object? Entry { get; init; }
    public bool Workspace { get; init; }
}
