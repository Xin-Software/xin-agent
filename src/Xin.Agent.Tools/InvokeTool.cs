using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.DependencyInjection;
using Xin.Agent.Core;
using Xin.Agent.Workflows;

namespace Xin.Agent.Tools;

[Activity("Xin", "Invoke a registered tool with the bound input.", "Invoke Tool")]
[FlowNode("Done")]
public sealed class InvokeTool : ModuleActivity
{
    [Input(DefaultValue = "")]
    [StringLength(256)]
    [RegisteredToolReference]
    public Input<string> Tool { get; set; } = default!;

    protected override string ResolveInput(ActivityExecutionContext context, string text, Dictionary<string, string> values, string block)
    {
        if (!text.TrimStart().StartsWith('{') || text.TrimStart().StartsWith("{{", StringComparison.Ordinal))
            return Expand(text, values, block);
        using var document = JsonDocument.Parse(text);
        var key = Tool.Get(context);
        var catalog = context.GetRequiredService<Catalog>();
        var schema = catalog.TryCallable(key, out var callable) ? callable.Input.ToolParameters() : Resolve(context).Descriptor.InputSchema;
        object? Bind(JsonElement value, JsonElement expected)
        {
            if (value.ValueKind == JsonValueKind.Object && expected.TryGetProperty("properties", out var fields))
                return value.EnumerateObject().ToDictionary(p => p.Name, p =>
                    fields.TryGetProperty(p.Name, out var field) ? Bind(p.Value, field) : p.Value);
            if (value.ValueKind == JsonValueKind.Array && expected.TryGetProperty("items", out var items))
                return value.EnumerateArray().Select(item => Bind(item, items)).ToArray();
            if (value.ValueKind != JsonValueKind.String) return value;
            var literal = value.GetString()!;
            var expanded = Expand(literal, values, block);
            if (expected.GetProperty("type").GetString() != "string" && literal.StartsWith("{{", StringComparison.Ordinal) && literal.EndsWith("}}", StringComparison.Ordinal))
                return JsonSerializer.Deserialize<JsonElement>(expanded);
            return expanded;
        }
        var input = JsonSerializer.Serialize(Bind(document.RootElement, schema));
        if (input.Length > 8192) throw new InvalidDataException("tool_input_limit");
        return input;
    }

    protected override ValueTask<bool> Defer(ActivityExecutionContext context, WorkflowRow row, string input)
    {
        var key = Tool.Get(context);
        using var arguments = JsonDocument.Parse(input);
        if (context.GetRequiredService<Catalog>().TryCallable(key, out var callable))
            return CallWorkflow.BeginCall(context, key, callable.Input.ToolInput(arguments.RootElement), ResumeTool, true);
        var tool = Resolve(context);
        if (!tool.Descriptor.RequiresApproval) return ValueTask.FromResult(false);
        tool.ValidateInput(arguments.RootElement);
        context.GetRequiredService<IToolOperations>().StageToolApproval(context.ExecutionRunId(), context.Id, row.Id, tool.Resource, arguments.RootElement);
        context.SetProperty("proposedInput", input);
        context.CreateBookmark(ResumeApproved);
        return ValueTask.FromResult(true);
    }

    private async ValueTask ResumeTool(ActivityExecutionContext context)
    {
        var receipt = context.GetRequiredService<IWorkflowInvocations>().Consume(context.ExecutionRunId(), context.Id).Single();
        if (receipt.State == "completed") await Follow(context, Row(context), receipt.Output!, ["Done"]);
        else await Fail(context, Row(context), "child_" + receipt.State);
    }

    private async ValueTask ResumeApproved(ActivityExecutionContext context)
    {
        var row = Row(context);
        if (context.GetRequiredService<IBlockState>().QuestionAnswer(context.Id) != "approve")
        {
            await Fail(context, row, "approval_denied");
            return;
        }
        var result = await InvokeAsync(context, context.GetProperty<string>("proposedInput")!);
        await Follow(context, row, result.Output, [result.Outcome]);
    }

    private IRegisteredTool Resolve(ActivityExecutionContext context) =>
        context.GetServices<IRegisteredTool>().SingleOrDefault(item => item.Binding == Tool.Get(context))
            ?? throw new InvalidDataException("registered_tool_unavailable");

    public override async ValueTask<(string Output, string Outcome)> InvokeAsync(ActivityExecutionContext context, string input)
    {
        var tool = Resolve(context);
        using var args = JsonDocument.Parse(input);
        var result = await tool.InvokeAsync(args.RootElement, context.ExecutionRunId(),
            context.GetRequiredService<IToolOperations>(), context.CancellationToken);
        return (result, "Done");
    }
}
