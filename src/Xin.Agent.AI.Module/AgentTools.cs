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
        var args = JsonSerializer.SerializeToElement(arguments);
        var run = context.ExecutionRunId();
        var typed = context.GetRequiredService<Catalog>().UsesTypedData(context.GetRequiredService<IBlockState>().BlockVersion(run));
        var result = await tool.InvokeForWorkflowAsync(args, run, context.GetRequiredService<IToolOperations>(), cancellationToken, typed);
        return JsonSerializer.Deserialize<JsonElement>(result);
    }
}
