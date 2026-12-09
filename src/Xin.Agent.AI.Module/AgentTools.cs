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

    internal static void RegisterLocalAdapters(IServiceCollection services, Catalog catalog)
    {
        services.AddAgentTool(catalog, new("service_name", "tool", "service_name", ServiceNameTool.Function));
        if (!services.Any(s => s.ServiceType == typeof(ILocalToolRunner))) return;
        services.AddAgentTool(catalog, new("list_files", "tool", "list_files", context => AIFunctionFactory.Create(
            (CancellationToken ct) => Invoke(context, new { operation = "list" }, "list_files", ct), "list_files")));
        services.AddAgentTool(catalog, new("read_file", "tool", "read_file", context => AIFunctionFactory.Create(
            (string name, CancellationToken ct) => Invoke(context, new { operation = "read", name }, "read_file", ct), "read_file")));
        if (catalog.Supports("local"))
            services.AddAgentTool(catalog, new("write_file", "tool", "write_file", context => AIFunctionFactory.Create(
                (string name, string text, CancellationToken ct) => Invoke(context, new { operation = "write", name, text }, "write_file", ct), "write_file")));
        foreach (var command in catalog.Resources.Where(r => r.Type == "command"))
        {
            var grant = "command:" + command.Id;
            services.AddAgentTool(catalog, new(grant, command.Type, command.Id, context => AIFunctionFactory.Create(
                (string stdin, CancellationToken ct) => Invoke(context, new { operation = "command", command = command.Id, stdin }, grant, ct), command.Id)));
        }
    }

    private static Task<string> Invoke(ActivityExecutionContext context, object args, string grant, CancellationToken ct) =>
        context.GetRequiredService<ILocalToolRunner>().Invoke(JsonSerializer.Serialize(args), context.ExecutionRunId(), context.GetRequiredService<IToolOperations>(), ct, grant);
}
