using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xin.Agent.Service;

namespace Xin.Agent.AI;

internal sealed class WorkflowModel(Models models, ISessionStore sessions, IResourceUse resources, IResourceAccounting accounting, IEnumerable<AgentTool> registrations) : IWorkflowModel
{
    private readonly Dictionary<string, AgentTool> toolsByGrant = registrations.ToDictionary(t => t.Grant);

    public async Task<string> Invoke(
        WorkflowRow row,
        string prompt,
        ActivityExecutionContext context
    )
    {
        var run = context.RootRun();
        var alias =
            row.Model == "session.model" ? sessions.SessionModel(run)?.Id ?? "default" : row.Model;
        var profile = models.Resolve(alias);
        resources.RecordResource(run, profile.Resource);
        using var client = new GuardedClient(
            profile.Client,
            accounting,
            run,
            profile.OutputCap,
            profile.InputCap,
            profile.ContextBytes
        );
        if (row.Schema?.Count > 0)
            prompt +=
                "\nReturn a JSON object with these field types: "
                + JsonSerializer.Serialize(row.Schema);
        var messages = new List<ChatMessage>();
        if (row.History)
            foreach (var (user, text) in sessions.ChatHistory(run))
                messages.Add(new(user ? ChatRole.User : ChatRole.Assistant, text));
        messages.Add(new(ChatRole.User, prompt));
        string result;
        if (row.Kind == "Inference")
            result = (
                await client.GetResponseAsync(
                    messages,
                    cancellationToken: context.CancellationToken
                )
            ).Text;
        else
        {
            var tools = new List<AITool>();
            foreach (var grant in row.Tools ?? [])
            {
                if (!toolsByGrant.TryGetValue(grant, out var tool))
                    throw new InvalidDataException("Tool grant unavailable.");
                resources.DemandResource(run, tool.ResourceType, tool.ResourceId);
                tools.Add(tool.Bind(context));
            }
            var agent = new ChatClientAgent(client, tools: tools);
            result = (
                await agent.RunAsync(messages, cancellationToken: context.CancellationToken)
            ).Text;
        }
        if (result.Length > 8192)
            throw new InvalidDataException("result_limit");
        if (row.Schema?.Count > 0)
        {
            using var doc = JsonDocument.Parse(result);
            foreach (var (key, type) in row.Schema)
                if (
                    !doc.RootElement.TryGetProperty(key, out var v)
                    || type switch
                    {
                        "number" => v.ValueKind != JsonValueKind.Number,
                        "boolean" => v.ValueKind
                            is not (JsonValueKind.True or JsonValueKind.False),
                        _ => v.ValueKind != JsonValueKind.String,
                    }
                )
                    throw new InvalidDataException("structured_result_mismatch");
        }
        return result;
    }
}

[Elsa.Workflows.Attributes.Activity("Xin")]
public sealed class AuthoredAgent : ModuleActivity
{
    public override async ValueTask<(string, string)> InvokeAsync(ActivityExecutionContext context, string input) =>
        (await context.GetRequiredService<IWorkflowModel>().Invoke(Row(context), input, context), "done");
}

[Elsa.Workflows.Attributes.Activity("Xin")]
public sealed class AuthoredInference : ModuleActivity
{
    public override async ValueTask<(string, string)> InvokeAsync(ActivityExecutionContext context, string input) =>
        (await context.GetRequiredService<IWorkflowModel>().Invoke(Row(context), input, context), "done");
}
