using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;

namespace Xin.Agent.Service;

public static class Recovery
{
    public static Run Inspect(HttpContext context, RunStore db, string id)
    {
        if (context.Items["operator"] is not true) throw new ApiError(403, "operator_required");
        return db.InspectForOperator(id);
    }

    public static async Task<Run> Reconcile(HttpContext context, RunStore db, string id, IWorkflowRuntime runtime, IWorkflowInstanceStore instances)
    {
        var run = Inspect(context, db, id);
        if (run.State is not ("interrupted" or "uncertain")) throw new ApiError(409, "recovery_unavailable");
        if (db.Ambiguous(id) || !db.PolicyCurrent(run) ||
            await instances.FindAsync(new WorkflowInstanceFilter { Id = id }, context.RequestAborted) == null)
            throw new ApiError(409, "independent_evidence_required");
        var client = await runtime.CreateClientAsync(id);
        var state = await client.ExportStateAsync(context.RequestAborted);
        if (state.DefinitionVersionId != run.WorkflowVersion) throw new ApiError(409, "version_mismatch");
        switch (state.SubStatus)
        {
            case WorkflowSubStatus.Cancelled: db.Observe(run, "cancelled"); break;
            case WorkflowSubStatus.Faulted: db.Observe(run, "failed"); break;
            case WorkflowSubStatus.Finished when state.Output.TryGetValue("result", out var result) && result is string text:
                // A lost agent checkpoint cannot safely advance the session's revision.
                if (run.SessionId != null) throw new ApiError(409, "session_recovery_required");
                db.Observe(run, "completed", text);
                break;
            default: throw new ApiError(409, "independent_evidence_required");
        }
        return db.InspectForOperator(id);
    }
}

public sealed partial class RunStore
{
    internal Run InspectForOperator(string id)
    {
        lock (sync)
        {
            var owner = Scalar("SELECT owner FROM runs WHERE id=$0", id) as string ?? throw new ApiError(404, "unknown_run");
            return Get(owner, id);
        }
    }
}
