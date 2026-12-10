using Xin.Agent.Core;
using Xin.Agent.Workflows;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Xin.Agent.AI;

public sealed record AgentTool(string Grant, string ResourceType, string ResourceId, Func<ActivityExecutionContext, AIFunction> Bind);

public static class AgentTools
{
    public static void AddAgentTool(this IServiceCollection services, Catalog catalog, AgentTool tool)
    {
        catalog.RegisterTool(tool.Grant);
        services.AddSingleton(tool);
    }
}

internal sealed class RegisteredFunction(IRegisteredTool tool, ActivityExecutionContext context) : AIFunction
{
    internal bool FixtureJson => tool.Descriptor.Implementation == "external-process";
    public override string Name => tool.Descriptor.Name;
    public override string Description => tool.Resource.Description;
    public override JsonElement JsonSchema => tool.Descriptor.InputSchema;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var result = await tool.InvokeAsync(JsonSerializer.SerializeToElement(arguments), context.ExecutionRunId(),
            context.GetRequiredService<IToolOperations>(), cancellationToken);
        return JsonSerializer.Deserialize<JsonElement>(result);
    }
}
