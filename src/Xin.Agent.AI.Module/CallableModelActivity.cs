using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xin.Agent.Service;

namespace Xin.Agent.AI;

// Agent Framework owns model turns and invocable local tools. Workflow functions are external
// declarations. A serialized agent session and an Elsa bookmark bridge the durable tool wait.
public abstract class CallableModelActivity : ModuleActivity
{
    protected override async ValueTask<bool> Defer(
        ActivityExecutionContext context,
        WorkflowRow row,
        string input
    )
    {
        if (row.Tools?.Any(t => t.StartsWith("workflow:", StringComparison.Ordinal)) != true)
            return false;
        var messages = new List<ChatMessage>();
        if (row.History)
            foreach (
                var (user, text) in context
                    .GetRequiredService<ISessionStore>()
                    .ChatHistory(context.RootRun())
            )
                messages.Add(new(user ? ChatRole.User : ChatRole.Assistant, text));
        if (row.Schema?.Count > 0)
            input +=
                "\nReturn a JSON object with these field types: "
                + JsonSerializer.Serialize(row.Schema);
        messages.Add(new(ChatRole.User, input));
        await Turn(context, row, messages, 0);
        return true;
    }

    public override async ValueTask<(string, string)> InvokeAsync(
        ActivityExecutionContext context,
        string input
    ) =>
        (
            await context.GetRequiredService<IWorkflowModel>().Invoke(Row(context), input, context),
            "done"
        );

    private async ValueTask Turn(
        ActivityExecutionContext c,
        WorkflowRow row,
        List<ChatMessage> messages,
        int round
    )
    {
        var run = c.RootRun();
        var catalog = c.GetRequiredService<Catalog>();
        var resources = c.GetRequiredService<IResourceUse>();
        var model = c.GetRequiredService<Models>()
            .Resolve(
                row.Model == "session.model"
                    ? c.GetRequiredService<ISessionStore>().SessionModel(run)?.Id ?? "default"
                    : row.Model
            );
        resources.RecordResource(run, model.Resource);
        using var client = new GuardedClient(
            model.Client,
            c.GetRequiredService<IResourceAccounting>(),
            run,
            model.OutputCap,
            model.InputCap,
            model.ContextBytes
        );
        var targets = new Dictionary<string, CallableWorkflow>(StringComparer.Ordinal);
        var tools = new List<AITool>();
        foreach (var grant in row.Tools!)
        {
            if (catalog.Callables.TryGetValue(grant, out var target))
            {
                resources.DemandResource(run, "workflow", target.Name);
                targets.Add(target.Name, target);
                tools.Add(
                    AIFunctionFactory.CreateDeclaration(
                        target.Name,
                        target.Description,
                        target.Input.ToolParameters(),
                        JsonSerializer.SerializeToElement(target.Output.Schema())
                    )
                );
            }
            else
            {
                var tool = c.GetRequiredService<IEnumerable<AgentTool>>()
                    .Single(t => t.Grant == grant);
                resources.DemandResource(run, tool.ResourceType, tool.ResourceId);
                tools.Add(tool.Bind(c));
            }
        }
        if (tools.Select(t => t.Name).Distinct().Count() != tools.Count)
            throw new InvalidDataException("duplicate_tool_name");
        IReadOnlyList<ChatMessage> response;
        string? checkpoint = null;
        if (row.Kind == "Inference")
            response = (
                await client.GetResponseAsync(
                    messages,
                    new ChatOptions { Tools = tools },
                    c.CancellationToken
                )
            ).Messages.ToArray();
        else
        {
#pragma warning disable MAAI001 // Pinned MAF supports mixing external declarations with locally invoked functions.
            var agent = new ChatClientAgent(
                client,
                new ChatClientAgentOptions
                {
                    ChatOptions = new ChatOptions { Tools = tools },
                    EnableInvocableFunctionBypassing = true,
                }
            );
#pragma warning restore MAAI001
            var prior = c.GetProperty<string>("agentSession");
            using var doc = prior == null ? null : JsonDocument.Parse(prior);
            var session =
                doc == null
                    ? await agent.CreateSessionAsync(c.CancellationToken)
                    : await agent.DeserializeSessionAsync(
                        doc.RootElement,
                        cancellationToken: c.CancellationToken
                    );
            var turn = await agent.RunAsync(
                messages,
                session,
                cancellationToken: c.CancellationToken
            );
            response = turn.Messages.ToArray();
            checkpoint = (
                await agent.SerializeSessionAsync(session, cancellationToken: c.CancellationToken)
            ).GetRawText();
        }
        var pending =
            response.LastOrDefault()?.Contents.OfType<FunctionCallContent>().ToArray() ?? [];
        if (pending.Length == 0)
        {
            var text = response.LastOrDefault()?.Text ?? "";
            WorkflowModel.ValidateResult(row, text);
            await Follow(c, row, text, ["done"]);
            return;
        }
        if (checkpoint != null)
            catalog.Secrets.Reject(checkpoint);
        if (checkpoint?.Length > 65536)
            throw new InvalidDataException("session_limit");
        var batch = pending
            .Select(call =>
            {
                if (
                    string.IsNullOrEmpty(call.CallId)
                    || !targets.TryGetValue(call.Name, out var target)
                )
                    throw new InvalidDataException("unexpected_tool_call");
                var args = JsonSerializer.SerializeToElement(call.Arguments);
                return new WorkflowCall(
                    round + "/" + call.CallId,
                    target.Binding,
                    target.Input.ToolInput(args)
                );
            })
            .ToArray();
        var bookmark = WorkflowCall.WaitId(run, c.Id, round);
        c.GetRequiredService<IWorkflowInvocations>().BeginCalls(run, c.Id, bookmark, batch, true);
        c.SetProperty("agentSession", checkpoint);
        c.SetProperty("callRound", round);
        c.CreateBookmark(new CreateBookmarkArgs { BookmarkId = bookmark, Callback = ResumeTools });
    }

    private async ValueTask ResumeTools(ActivityExecutionContext c)
    {
        var row = Row(c);
        var calls = c.GetRequiredService<IWorkflowInvocations>();
        var receipts = calls.Results(c.RootRun(), c.Id);
        calls.Consume(c.RootRun(), c.Id);
        try
        {
            if (receipts.Count == 0 || receipts.Any(r => r.State != "completed"))
                throw new InvalidDataException("workflow_tool_failed");
            if (row.Kind == "Inference")
            {
                var output =
                    receipts.Count == 1
                        ? receipts[0].Output!
                        : JsonSerializer.Serialize(
                            receipts.Select(r => new
                            {
                                callId = ProviderCallId(r),
                                result = r.Output,
                            })
                        );
                WorkflowModel.ValidateResult(row, output);
                await Follow(c, row, output, ["done"]);
                return;
            }
            var content = receipts
                .Select(r =>
                    (AIContent)
                        new FunctionResultContent(
                            ProviderCallId(r),
                            c.GetRequiredService<Catalog>()
                                .Callables[r.Binding]
                                .Output.Decode(r.Output!)
                        )
                )
                .ToList();
            await Turn(c, row, [new(ChatRole.Tool, content)], c.GetProperty<int>("callRound") + 1);
        }
        catch (Exception e)
            when (e is not OperationCanceledException
                && !c.CancellationToken.IsCancellationRequested
            )
        {
            await Fail(c, row, e.GetType().Name);
        }
    }

    private static string ProviderCallId(Invocation receipt) =>
        receipt.Key[(receipt.Key.IndexOf('/') + 1)..];
}
