namespace Xin.Agent.Workflows;

public interface IExecutionMaintenance
{
    Task PollAsync(CancellationToken cancellationToken);
}

// Durable integration receipt access; it does not schedule workflow activities.
public sealed record ResumeInput(string Workflow, Func<string, string> Read, string ActivityKind, Func<string, bool> Ready);

public sealed record ExecutionConcurrency(int Slots);
