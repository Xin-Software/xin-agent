using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xin.Agent.Service;

namespace Xin.Agent.AI;

internal sealed class WorkflowModel(Models models, RunStore store) : IWorkflowModel
{
    public async Task<string> Invoke(
        WorkflowRow row,
        string prompt,
        ActivityExecutionContext context
    )
    {
        var run = context.RootRun();
        var alias =
            row.Model == "session.model" ? store.SessionModel(run)?.Id ?? "default" : row.Model;
        var profile = models.Resolve(alias);
        store.RecordResource(run, profile.Resource);
        using var client = new GuardedClient(
            profile.Client,
            store,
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
            foreach (var (user, text) in store.ChatHistory(run))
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
                Task<string> InvokeFile(object args, CancellationToken ct) =>
                    context
                        .GetRequiredService<LocalTools>()
                        .Invoke(JsonSerializer.Serialize(args), run, store, ct, grant);
                tools.Add(
                    grant switch
                    {
                        "service_name" => ServiceNameTool.Function(context),
                        "list_files" => AIFunctionFactory.Create(
                            (CancellationToken ct) => InvokeFile(new { operation = "list" }, ct),
                            grant
                        ),
                        "read_file" => AIFunctionFactory.Create(
                            (string name, CancellationToken ct) =>
                                InvokeFile(new { operation = "read", name }, ct),
                            grant
                        ),
                        "write_file" => AIFunctionFactory.Create(
                            (string name, string text, CancellationToken ct) =>
                                InvokeFile(
                                    new
                                    {
                                        operation = "write",
                                        name,
                                        text,
                                    },
                                    ct
                                ),
                            grant
                        ),
                        _ when grant.StartsWith("command:") => AIFunctionFactory.Create(
                            (string stdin, CancellationToken ct) =>
                                InvokeFile(
                                    new
                                    {
                                        operation = "command",
                                        command = grant[8..],
                                        stdin,
                                    },
                                    ct
                                ),
                            grant[8..]
                        ),
                        _ => throw new InvalidDataException("Tool grant unavailable."),
                    }
                );
            }
            var agent = new ChatClientAgent(client, tools: tools);
            result = (
                await agent.RunAsync(messages, cancellationToken: context.CancellationToken)
            ).Text;
        }
        if (result.Length > 8192)
            throw new InvalidDataException("result_limit");
        return result;
    }
}
