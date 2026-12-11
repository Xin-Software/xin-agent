using Xin.Agent.Core;
using Xin.Agent.Workflows;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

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
        var messages = context.GetRequiredService<WorkflowModel>().Messages(row, input, context.ExecutionRunId());
        await Turn(context, row, messages, 0);
        return true;
    }

    public override async ValueTask<(string, string)> InvokeAsync(
        ActivityExecutionContext context,
        string input
    ) =>
        (
            await context.GetRequiredService<IWorkflowModel>().Invoke(Row(context), input, context),
            Row(context).Kind == "Inference" && Row(context).ToolAssignmentIds != null ? "response" : "done"
        );

    private async ValueTask Turn(
        ActivityExecutionContext c,
        WorkflowRow row,
        List<ChatMessage> messages,
        int round
    )
    {
        var run = c.ExecutionRunId();
        var catalog = c.GetRequiredService<Catalog>();
        var resources = c.GetRequiredService<IResourceUse>();
        var model = c.GetRequiredService<WorkflowModel>();
        using var client = model.OpenClient(row, run, c);
        var targets = new Dictionary<string, CallableWorkflow>(StringComparer.Ordinal);
        var tools = new List<AITool>();
        foreach (var grant in row.Tools!)
        {
            if (catalog.TryCallable(grant, out var target))
            {
                resources.DemandResource(run, "workflow", target.Name);
                targets.Add(target.Name, target);
                tools.Add(
                    AIFunctionFactory.CreateDeclaration(
                        target.Name,
                        target.Description,
                        ModelParameters(target.Input, row.ArgumentsFor(grant)),
                        target.Outcomes == null ? JsonSerializer.SerializeToElement(target.Output!.Schema()) : null
                    )
                );
            }
            else
                tools.Add(model.Bind(grant, c));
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
            model.ValidateResult(row, text);
            await Follow(c, row, text, [row.Kind == "Inference" && row.ToolAssignmentIds != null ? "response" : "done"]);
            return;
        }
        if (row.Kind == "Inference" && pending.Length > 1 && catalog.UsesTypedData(c.GetRequiredService<IBlockState>().BlockVersion(run)))
            throw new InvalidDataException("inference_requires_single_call") { Data = { ["xin.diagnostic"] = "call_count" } };
        if (checkpoint != null)
            catalog.Secrets.Reject(checkpoint);
        if (checkpoint != null && System.Text.Encoding.UTF8.GetByteCount(checkpoint) > 65536)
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
                if (row.ArgumentsFor(target.Binding) is { } bound)
                {
                    var db = c.GetRequiredService<IBlockState>();
                    var typed = new TypedWorkflow(catalog.DesignFor(db.BlockVersion(run))!, catalog);
                    var values = WorkflowValues.Read(c);
                    var fields = args.Deserialize<Dictionary<string, JsonElement>>() ?? throw new InvalidDataException("invalid_tool_arguments");
                    if (bound.Keys.Any(fields.ContainsKey))
                        throw new InvalidDataException("workflow_bound_argument");
                    foreach (var (key, binding) in bound)
                        fields.Add(key, typed.Resolve(binding, values));
                    args = JsonSerializer.SerializeToElement(fields);
                }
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

    private static JsonElement ModelParameters(CallValue input, Dictionary<string, ValueBinding>? bound)
    {
        var parameters = input.ToolParameters();
        if (bound == null) return parameters;
        var schema = System.Text.Json.Nodes.JsonNode.Parse(parameters.GetRawText())!.AsObject();
        if (schema["enum"] != null) throw new InvalidDataException("Cannot project enumerated objects.");
        foreach (var key in bound.Keys) schema["properties"]!.AsObject().Remove(key);
        if (schema["required"] is System.Text.Json.Nodes.JsonArray required)
            for (int i = required.Count - 1; i >= 0; i--)
                if (bound.ContainsKey(required[i]!.GetValue<string>())) required.RemoveAt(i);
        return JsonSerializer.SerializeToElement(schema);
    }

    private async ValueTask ResumeTools(ActivityExecutionContext c)
    {
        var row = Row(c);
        var calls = c.GetRequiredService<IWorkflowInvocations>();
        var receipts = calls.Consume(c.ExecutionRunId(), c.Id);
        if (row.Routes.Any(r => r.Id == "failed") && receipts.Any(r => r.InvalidOutput || r.State == "failed") &&
            receipts.All(r => r.State is "completed" or "failed") && c.GetRequiredService<Catalog>().UsesTypedData(c.GetRequiredService<IBlockState>().BlockVersion(c.ExecutionRunId())))
        {
            await Fail(c, row, "child_failed", "child_failed");
            return;
        }
        if (receipts.Count == 0 || receipts.Any(r => r.InvalidOutput || r.State is "uncertain" or "interrupted"))
            throw new InvalidDataException("workflow_tool_integrity_failure");
        try
        {
            if (receipts.Any(r => r.State == "cancelled")) { await Fail(c, row, "child_cancelled"); return; }
            if (receipts.Any(r => r.State != "completed" && !(row.Kind == "Agent" && r.State == "failed")))
                throw new InvalidDataException("workflow_tool_failed");
            if (row.Kind == "Inference")
            {
                var catalog = c.GetRequiredService<Catalog>();
                if (catalog.UsesTypedData(c.GetRequiredService<IBlockState>().BlockVersion(c.ExecutionRunId())))
                {
                    if (receipts is not [var receipt] || !catalog.TryCallable(receipt.Binding, out var target))
                        throw new InvalidDataException("invalid_inference_receipt");
                    var value = JsonSerializer.SerializeToElement(target.DecodeResult(receipt.Outcome, receipt.Output!));
                    if (row.ToolAssignmentIds != null)
                    {
                        var assignment = row.ToolAssignmentIds.GetValueOrDefault(receipt.Binding) ?? throw new InvalidDataException("unknown_callable_assignment");
                        await Follow(c, row, value.GetRawText(), [WorkflowOutcome.PortId(assignment, receipt.Outcome ?? "done")]);
                        return;
                    }
                    var response = row.ResponseSchema == null
                        ? value.ValueKind == JsonValueKind.String ? value.GetString()! : throw new InvalidDataException("expected_string_response")
                        : value.GetRawText();
                    c.GetRequiredService<WorkflowModel>().ValidateResult(row, response);
                    await Follow(c, row, response, ["done"]);
                    return;
                }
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
                c.GetRequiredService<WorkflowModel>().ValidateResult(row, output);
                await Follow(c, row, output, ["done"]);
                return;
            }
            var content = receipts
                .Select(r =>
                    (AIContent)
                        new FunctionResultContent(
                            ProviderCallId(r),
                            r.State == "failed" ? new { error = "child_failed" } : c.GetRequiredService<Catalog>().TryCallable(r.Binding, out var target)
                                ? target.ModelResult(r.Outcome, r.Output!) : throw new InvalidDataException("callable_unavailable")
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
            await Fail(c, row, e.GetType().Name, e.Data.Contains("xin.value") ? "contract_invalid" : "activity_failed", e.Data["xin.diagnostic"] as string);
        }
    }

    private static string ProviderCallId(Invocation receipt) =>
        receipt.Key[(receipt.Key.IndexOf('/') + 1)..];
}
