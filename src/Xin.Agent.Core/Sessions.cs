namespace Xin.Agent.Core;

public sealed record RunSession(string SessionId, string Workflow, long Revision, ModelChoice? ModelProfile = null, string? WorkflowVersion = null)
{
    public string? Title { get; init; }
    public bool Archived { get; init; }
    public object? Entry { get; init; }
    public bool Workspace { get; init; }
}
