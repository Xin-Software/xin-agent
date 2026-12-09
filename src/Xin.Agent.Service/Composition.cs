using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Messages;

namespace Xin.Agent.Service;

public static class ExecutionIdentity
{
    public static string RootRun(this ActivityExecutionContext context) =>
        context.GetRequiredService<RunStore>().RootOf(context.WorkflowExecutionContext.Id);
}

[Activity("Xin")]
public sealed class InvokePinned : CodeActivity
{
    [Input] public Input<string> DefinitionVersion { get; set; } = default!;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var version = DefinitionVersion.Get(context);
        if (version is not ("xin-echo-v1" or "xin-inference-v1"))
            throw new InvalidOperationException("subworkflow_not_allowed");
        var run = context.RootRun();
        var store = context.GetRequiredService<RunStore>();
        var child = store.Child(run, context.Id, version);
        var runtime = context.GetRequiredService<IWorkflowRuntime>();
        var client = await runtime.CreateClientAsync(child);
        var existing = await context.GetRequiredService<IWorkflowInstanceStore>()
            .FindAsync(new WorkflowInstanceFilter { Id = child }, context.CancellationToken);
        if (existing == null)
        {
            var output = context.WorkflowExecutionContext.Output;
            var prompt = output.TryGetValue("result", out var previous) && previous is string text ? text : context.GetWorkflowInput<string>("prompt")!;
            await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
            {
                WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionVersionId(version),
                Input = new Dictionary<string, object> { ["prompt"] = prompt }
            }, context.CancellationToken);
        }
        var state = await client.ExportStateAsync(context.CancellationToken);
        if (state.DefinitionVersionId != version || state.SubStatus != WorkflowSubStatus.Finished ||
            !state.Output.TryGetValue("result", out var value) || value is not string result)
            throw new InvalidOperationException("subworkflow_incomplete");
        context.WorkflowExecutionContext.Output["result"] = result;
    }
}

public sealed partial class RunStore
{
    public string RootOf(string instance)
    {
        lock (sync) return Scalar("SELECT run FROM children WHERE child=$0", instance) as string ?? instance;
    }

    public string Child(string run, string occurrence, string version) => Write(() =>
    {
        if (Scalar("SELECT child FROM children WHERE run=$0 AND occurrence=$1 AND version=$2", run, occurrence, version) is string prior) return prior;
        if (Convert.ToInt64(Scalar("SELECT count(*) FROM children WHERE run=$0", run)) >= 4) throw new InvalidOperationException("subworkflow_limit");
        var child = Guid.NewGuid().ToString("N");
        Exec("INSERT INTO children VALUES($0,$1,$2,$3)", child, run, occurrence, version);
        Append(run, "subworkflow.started", new { child, version, occurrence });
        return child;
    });
}
