using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xin.Agent.Core;
using Xin.Agent.Workflows;

namespace Xin.Agent.AI;

// Native owner turns publish Context. Detached operations return individual receipts;
// neither MAF sessions nor function-invocation middleware own a second history.
public abstract class CustomModelActivity : DynamicModuleActivity
{
    private sealed record ResponseReceipt(JsonElement Context, string? FinishReason);

    protected override async ValueTask<bool> Defer(ActivityExecutionContext c, WorkflowRow row, string input)
    {
        WorkflowValues.WorkingContext(c, row.Id, JsonSerializer.Deserialize<JsonElement>(input));
        c.SetProperty("customRound", 0);
        await BeforeRequest(c);
        return true;
    }

    public override ValueTask<(string Output, string Outcome)> InvokeAsync(ActivityExecutionContext context, string input) =>
        throw new InvalidOperationException("Custom execution requires native owner turns.");

    private async ValueTask BeforeRequest(ActivityExecutionContext c)
    {
        var row = Row(c);
        if (row.ContextWorkflow is { } manager)
        {
            var catalog = c.GetRequiredService<Catalog>();
            if (manager.Revision != catalog.ToolRevision(manager.Binding)) throw new InvalidDataException("context_workflow_revision_changed");
            var round = c.GetProperty<int>("customRound");
            var bookmark = WorkflowCall.WaitId(c.ExecutionRunId(), c.Id, round * 1024);
            c.GetRequiredService<IWorkflowInvocations>().BeginCalls(c.ExecutionRunId(), c.Id, bookmark,
                [new("context/" + round, manager.Binding, WorkflowValues.WorkingContext(c, row.Id).GetRawText())]);
            c.CreateBookmark(new CreateBookmarkArgs { BookmarkId = bookmark, Callback = ResumeContext });
            return;
        }
        await Request(c);
    }

    private async ValueTask ResumeContext(ActivityExecutionContext c)
    {
        var row = Row(c);
        var receipt = c.GetRequiredService<IWorkflowInvocations>().Consume(c.ExecutionRunId(), c.Id).Single();
        if (receipt.Operational is { } operation)
        {
            if (receipt.InvalidOutput || receipt.State is not ("failed" or "cancelled")) throw new InvalidDataException("context_receipt_integrity");
            await Propagate(c, row, operation);
            return;
        }
        if (receipt.InvalidOutput || receipt.State is "uncertain" or "interrupted") throw new InvalidDataException("context_receipt_integrity");
        if (receipt.State != "completed") throw new InvalidDataException("context_management_execution_terminated");
        if (receipt.Outcome != row.ContextWorkflow!.Outcome)
        {
            await Fail(c, row, "context_management_unsuccessful");
            return;
        }
        await ResumeChecked(c, row, async () =>
        {
            // Replacement, not append. The old Context has no independent session copy.
            WorkflowValues.WorkingContext(c, row.Id, JsonSerializer.Deserialize<JsonElement>(receipt.Output!));
            await Request(c);
        });
    }

    private async ValueTask Request(ActivityExecutionContext c)
    {
        var row = Row(c);
        var current = WorkflowValues.WorkingContext(c, row.Id);
        ContextContract.Validate(current, allowPendingCalls: false);
        c.SetProperty("customPhase", "model");
        await StartOperation(c, row, current.GetRawText());
    }

    private List<AITool> Declarations(ActivityExecutionContext c, WorkflowRow row)
    {
        var catalog = c.GetRequiredService<Catalog>();
        var result = new List<AITool>();
        foreach (var binding in row.Tools ?? [])
        {
            if (catalog.TryCallable(binding, out var callable))
            {
                c.GetRequiredService<IResourceUse>().DemandResource(c.ExecutionRunId(), "workflow", callable.Name);
                result.Add(AIFunctionFactory.CreateDeclaration(callable.Name, callable.Description,
                    CallableModelActivity.ModelParameters(callable.Input, row.ArgumentsFor(binding)), null));
            }
            else
            {
                var function = c.GetRequiredService<WorkflowModel>().Bind(binding, c);
                // Declarations are data only. Execution happens solely in the owner-selected tool phase.
                result.Add(AIFunctionFactory.CreateDeclaration(function.Name, function.Description, ((AIFunctionDeclaration)function).JsonSchema, null));
            }
        }
        if (result.Select(t => t.Name).Distinct().Count() != result.Count) throw ValueSchema.Error("tools", "Duplicate tool names.");
        return result;
    }

    internal override async ValueTask<OperationOutput> ExecuteOperation(ActivityExecutionContext c, string input)
    {
        var row = Row(c);
        if (c.GetProperty<string>("customPhase") == "tool")
        {
            var call = JsonSerializer.Deserialize<FunctionCallContent>(input, WorkflowDesign.Json)!;
            var function = c.GetRequiredService<WorkflowModel>().Bind(c.GetProperty<string>("customToolBinding")!, c) as AIFunction
                ?? throw new InvalidDataException("tool_unavailable");
            using var correlation = new ToolInvocationScope(c.GetProperty<string>("customApproval"));
            var value = await function.InvokeAsync(new AIFunctionArguments(call.Arguments ?? new Dictionary<string, object?>()), OperationTokens.Token(c));
            return new(JsonSerializer.Serialize(value, WorkflowDesign.Json), "$custom-tool");
        }
        using var client = c.GetRequiredService<WorkflowModel>().OpenClient(row, c.ExecutionRunId(), c);
        client.AuthoritativeContext = true;
        client.CompactHistory = false;
        var response = await client.GetResponseAsync(ContextMessages.Read(JsonSerializer.Deserialize<JsonElement>(input)),
            new ChatOptions { Tools = Declarations(c, row) }, OperationTokens.Token(c));
        if (response.Messages.Count == 0 || response.Messages.Any(m => m.Role != ChatRole.Assistant))
            throw ValueSchema.Error("response", "Expected assistant response messages.");
        var messages = ContextMessages.Write(response.Messages);
        return new(JsonSerializer.Serialize(new ResponseReceipt(messages, response.FinishReason?.Value), WorkflowDesign.Json), "$custom-model");
    }

    internal override async ValueTask CompleteOperation(ActivityExecutionContext c, OperationOutput output)
    {
        var row = Row(c);
        if (output.Outcome == "$custom-tool")
        {
            var call = CurrentCall(c);
            Append(c, [new(ChatRole.Tool, [new FunctionResultContent(call.CallId, JsonSerializer.Deserialize<JsonElement>(output.Value))])]);
            c.SetProperty("customToolIndex", c.GetProperty<int>("customToolIndex") + 1);
            await ExecuteNextTool(c);
            return;
        }
        if (output.Outcome != "$custom-model") throw new InvalidDataException("invalid_custom_receipt");
        var receipt = JsonSerializer.Deserialize<ResponseReceipt>(output.Value, WorkflowDesign.Json)!;
        var response = ContextMessages.Read(receipt.Context, forRequest: false);
        Append(c, response);
        var calls = response.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToArray();
        if (row.Kind == "Custom Inference" || calls.Length == 0)
        {
            var result = JsonSerializer.Serialize(new
            {
                context = WorkflowValues.WorkingContext(c, row.Id),
                response = new { messages = receipt.Context.GetProperty("messages"), text = string.Concat(response.Select(m => m.Text)), finishReason = receipt.FinishReason }
            });
            await Follow(c, row, result, ["done"]);
            return;
        }
        // Only this settled, newly received response establishes actionable calls.
        // Historical calls in author-supplied Context are never scanned for execution.
        c.SetProperty("customCalls", JsonSerializer.Serialize(calls, WorkflowDesign.Json));
        c.SetProperty("customToolIndex", 0);
        await ExecuteNextTool(c);
    }

    private void Append(ActivityExecutionContext c, IEnumerable<ChatMessage> messages)
    {
        var row = Row(c);
        var prior = ContextMessages.Read(WorkflowValues.WorkingContext(c, row.Id), forRequest: false);
        WorkflowValues.WorkingContext(c, row.Id, ContextMessages.Write(prior.Concat(messages)));
    }

    private FunctionCallContent[] Calls(ActivityExecutionContext c) => JsonSerializer.Deserialize<FunctionCallContent[]>(c.GetProperty<string>("customCalls")!, WorkflowDesign.Json)!;
    private FunctionCallContent CurrentCall(ActivityExecutionContext c) => Calls(c)[c.GetProperty<int>("customToolIndex")];

    private async ValueTask ExecuteNextTool(ActivityExecutionContext c)
    {
        var row = Row(c);
        var calls = Calls(c);
        var index = c.GetProperty<int>("customToolIndex");
        if (index == calls.Length)
        {
            c.SetProperty("customCalls", (string?)null);
            c.SetProperty("customRound", c.GetProperty<int>("customRound") + 1);
            await BeforeRequest(c);
            return;
        }
        var call = calls[index];
        var catalog = c.GetRequiredService<Catalog>();
        var selected = (row.Tools ?? []).Select(binding => new { Binding = binding, Callable = catalog.TryCallable(binding, out var target) ? target : null }).ToArray();
        var callable = selected.SingleOrDefault(t => t.Callable?.Name == call.Name);
        if (callable?.Callable is { } target)
        {
            var arguments = JsonSerializer.SerializeToElement(call.Arguments);
            if (row.ArgumentsFor(callable.Binding) is { } bound)
            {
                var fields = arguments.Deserialize<Dictionary<string, JsonElement>>() ?? throw ValueSchema.Error("arguments", "Expected an object.");
                if (bound.Keys.Any(fields.ContainsKey)) throw ValueSchema.Error("arguments", "A model cannot supply workflow-owned arguments.");
                // The configured row already contains visit-resolved trusted literals.
                foreach (var (name, binding) in bound)
                {
                    if (binding.Kind != "literal") throw new InvalidDataException("unresolved_trusted_argument");
                    fields.Add(name, binding.Value);
                }
                arguments = JsonSerializer.SerializeToElement(fields);
            }
            var round = c.GetProperty<int>("customRound");
            var bookmark = WorkflowCall.WaitId(c.ExecutionRunId(), c.Id, round * 1024 + index + 1);
            c.GetRequiredService<IWorkflowInvocations>().BeginCalls(c.ExecutionRunId(), c.Id, bookmark,
                [new(round + "/" + call.CallId, callable.Binding, target.Input.ToolInput(arguments))], true);
            c.CreateBookmark(new CreateBookmarkArgs { BookmarkId = bookmark, Callback = ResumeTool });
            return;
        }
        var functions = selected.Where(t => t.Callable == null).Select(t => new { t.Binding, Function = c.GetRequiredService<WorkflowModel>().Bind(t.Binding, c) });
        var tool = functions.SingleOrDefault(t => t.Function.Name == call.Name) ?? throw ValueSchema.Error("tool", "The response selected an unassigned tool.");
        c.SetProperty("customToolBinding", tool.Binding);
        var registered = c.GetServices<IRegisteredTool>().SingleOrDefault(t => t.Binding == tool.Binding);
        if (registered?.Descriptor.RequiresApproval == true)
        {
            var arguments = JsonSerializer.SerializeToElement(call.Arguments);
            registered.ValidateInput(arguments);
            var id = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                c.Id + "/" + c.GetProperty<int>("customRound") + "/" + index + "/" + call.CallId)));
            c.GetRequiredService<IToolOperations>().StageToolApproval(c.ExecutionRunId(), c.Id, row.Id, registered.Resource, arguments, id);
            c.SetProperty("customApproval", id);
            c.CreateBookmark(ResumeApproval);
            return;
        }
        c.SetProperty("customApproval", (string?)null);
        c.SetProperty("customPhase", "tool");
        await StartOperation(c, row, JsonSerializer.Serialize(call, WorkflowDesign.Json));
    }

    private async ValueTask ResumeApproval(ActivityExecutionContext c)
    {
        var row = Row(c);
        if (c.GetRequiredService<IBlockState>().QuestionAnswer(c.GetProperty<string>("customApproval")!) != "approve")
        {
            await Fail(c, row, "approval_denied");
            return;
        }
        await ResumeChecked(c, row, async () =>
        {
            c.SetProperty("customPhase", "tool");
            await StartOperation(c, row, JsonSerializer.Serialize(CurrentCall(c), WorkflowDesign.Json));
        });
    }

    private async ValueTask ResumeTool(ActivityExecutionContext c)
    {
        var row = Row(c);
        var receipt = c.GetRequiredService<IWorkflowInvocations>().Consume(c.ExecutionRunId(), c.Id).Single();
        if (receipt.InvalidOutput || receipt.State is "uncertain" or "interrupted") throw new InvalidDataException("custom_tool_integrity");
        if (receipt.State != "completed" && receipt.Operational == null) throw new InvalidDataException("custom_tool_execution_terminated");
        if (receipt.Operational != null && receipt.State is not ("failed" or "cancelled")) throw new InvalidDataException("custom_tool_integrity");
        object result = receipt.Operational is { } operation ? CallableModelActivity.ModelOperation(operation)
            : receipt.State == "completed" && c.GetRequiredService<Catalog>().TryCallable(receipt.Binding, out var target)
                ? target.ModelResult(receipt.Outcome, receipt.Output!)
                : throw new InvalidDataException("custom_tool_receipt_unavailable");
        await ResumeChecked(c, row, async () =>
        {
            Append(c, [new(ChatRole.Tool, [new FunctionResultContent(CurrentCall(c).CallId, result)])]);
            c.SetProperty("customToolIndex", c.GetProperty<int>("customToolIndex") + 1);
            await ExecuteNextTool(c);
        });
    }
}

[Elsa.Workflows.Attributes.Activity("Xin")]
public sealed class CustomInference : CustomModelActivity;

[Elsa.Workflows.Attributes.Activity("Xin")]
public sealed class CustomAgent : CustomModelActivity;
