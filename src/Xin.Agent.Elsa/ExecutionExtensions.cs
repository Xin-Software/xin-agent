namespace Xin.Agent.Workflows;

public interface IExecutionMaintenance
{
    Task PollAsync(CancellationToken cancellationToken);
}

// A legacy bookmarked workflow may take its resume value from an integration.
public sealed record ResumeInput(string Workflow, Func<string, string> Read);

public sealed record ExecutionConcurrency(int Slots);
