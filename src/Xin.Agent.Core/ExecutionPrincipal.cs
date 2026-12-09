namespace Xin.Agent.Service;

[Flags]
public enum ExecutionRole { Runner = 1, Operator = 2 }

public sealed record ExecutionPrincipal(string Subject, ExecutionRole Roles, IReadOnlySet<string>? ResourceGrants = null)
{
    public bool IsOperator => Roles.HasFlag(ExecutionRole.Operator);
}

public sealed record LocalPrincipals(ExecutionPrincipal Runner, ExecutionPrincipal Operator)
{
    public static LocalPrincipals Dedicated { get; } = new(
        new("local-runner", ExecutionRole.Runner), new("local-operator", ExecutionRole.Operator));
}
