using Xin.Agent.Core;
using Xin.Agent.Workflows;
using Xin.Agent.Persistence.Sqlite;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;

namespace Xin.Agent.Hosting;

public static class Recovery
{
    public static Run Inspect(HttpContext context, RunStore db, string id)
    {
        if (!Protocol.Principal(context).IsOperator) throw new ApiError(403, "operator_required");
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
            case WorkflowSubStatus.Finished when !state.Output.ContainsKey("operation") && state.Output.TryGetValue("result", out var result):
                // A lost agent checkpoint cannot safely advance the session's revision.
                if (run.SessionId != null) throw new ApiError(409, "session_recovery_required");
                db.Observe(run, "completed", System.Text.Json.JsonSerializer.Serialize(result));
                break;
            default: throw new ApiError(409, "independent_evidence_required");
        }
        return db.InspectForOperator(id);
    }
}
