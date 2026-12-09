using Xin.Agent.Core;
using Xin.Agent.Workflows;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Microsoft.Extensions.AI;

namespace Xin.Agent.AI;

internal static class ServiceNameTool
{
    public static AIFunction Function(ActivityExecutionContext context) =>
        AIFunctionFactory.Create(() => Execute(context), "service_name");

    public static string Execute(ActivityExecutionContext context) =>
        context.GetRequiredService<IToolOperations>().ServiceName(context.ExecutionRunId());
}

[Activity("Xin")]
public sealed class ProposeTool : CodeActivity
{
    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var store = context.GetRequiredService<IToolOperations>();
        var run = context.ExecutionRunId();
        var model = context.GetRequiredService<Models>().Resolve("default");
        using var client = model.Open(run, store, context.GetRequiredService<IResourceAccounting>());
        var response = await client.GetResponseAsync(context.GetWorkflowInput<string>("prompt")!,
            new ChatOptions { Tools = [ServiceNameTool.Function(context)], ToolMode = ChatToolMode.RequireAny },
            context.CancellationToken);
        var call = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Single();
        if (call.Name != "service_name" || call.Arguments is { Count: > 0 } || call.CallId.Length is 0 or > 128)
            throw new InvalidOperationException("tool_request_denied");
        store.Propose(run, call.CallId);
    }
}

[Activity("Xin")]
public sealed class ExecuteTool : CodeActivity
{
    protected override void Execute(ActivityExecutionContext context)
    {
        var store = context.GetRequiredService<IToolOperations>();
        store.ExecuteProposed(context.ExecutionRunId());
    }
}

[Activity("Xin")]
public sealed class CompleteTool : ModelActivity
{
    protected override async Task<string> CompleteAsync(IChatClient client, string prompt, ActivityExecutionContext context, CancellationToken ct)
    {
        var pair = context.GetRequiredService<IToolOperations>().ToolPair(context.ExecutionRunId());
        var response = await client.GetResponseAsync([
            new ChatMessage(ChatRole.User, prompt),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(pair.CallId, "service_name")]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent(pair.CallId, pair.Result)])
        ], cancellationToken: ct);
        if (response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Any())
            throw new InvalidOperationException("unexpected_tool_call");
        return response.Text;
    }
}
