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
public sealed class InvokeTool : DynamicModuleActivity
{
    [Input(DefaultValue = "")]
    [StringLength(256)]
    [RegisteredToolReference]
    public Input<string> Tool { get; set; } = default!;

    protected override ValueTask<bool> Defer(ActivityExecutionContext context, WorkflowRow row, string input)
    {
        var key = Tool.Get(context);
        using var arguments = JsonDocument.Parse(input);
        var tool = Resolve(context);
        if (!tool.Descriptor.RequiresApproval) return ValueTask.FromResult(false);
        tool.ValidateInput(arguments.RootElement);
        context.GetRequiredService<IToolOperations>().StageToolApproval(context.ExecutionRunId(), context.Id, row.Id, tool.Resource, arguments.RootElement);
        context.SetProperty("proposedInput", input);
        context.CreateBookmark(ResumeApproved);
        return ValueTask.FromResult(true);
    }

    private async ValueTask ResumeApproved(ActivityExecutionContext context)
    {
        var row = Row(context);
        if (context.GetRequiredService<IBlockState>().QuestionAnswer(context.Id) != "approve")
        {
            await Fail(context, row, "approval_denied");
            return;
        }
        await ResumeChecked(context, row, async () =>
        {
            if (Operation != null)
            {
                await StartOperation(context, row, context.GetProperty<string>("proposedInput")!);
                return;
            }
            var result = await InvokeAsync(context, context.GetProperty<string>("proposedInput")!);
            await Follow(context, row, result.Output, [result.Outcome]);
        });
    }

    private IRegisteredTool Resolve(ActivityExecutionContext context) =>
        context.GetServices<IRegisteredTool>().SingleOrDefault(item => item.Binding == Tool.Get(context))
            ?? throw new InvalidDataException("registered_tool_unavailable");

    public override async ValueTask<(string Output, string Outcome)> InvokeAsync(ActivityExecutionContext context, string input)
    {
        var tool = Resolve(context);
        using var args = JsonDocument.Parse(input);
        var run = context.ExecutionRunId();
        var result = await tool.InvokeValueAsync(args.RootElement, run, context.GetRequiredService<IToolOperations>(), OperationTokens.Token(context));
        return (result.GetRawText(), "Done");
    }
}
