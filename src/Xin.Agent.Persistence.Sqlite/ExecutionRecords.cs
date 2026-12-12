using System.Text.Json;
using Xin.Agent.Core;

namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore
{
    public ExecutionRecordChange RecordChange(string owner, string run)
    {
        lock (writer.Sync)
        {
            var execution = Get(owner, run);
            return new(run, Convert.ToInt64(writer.Scalar("SELECT record_revision FROM runs WHERE id=$0", run)), execution.State);
        }
    }
    public void CheckpointObserved(string run) => writer.Write(() =>
    {
        writer.Changed(run);
        return writer.Exec("UPDATE runs SET checkpoint_at=$1 WHERE id=$0", run, Now());
    });

    public ExecutionRecord Execution(string owner, string id)
    {
        lock (writer.Sync)
        {
            var run = Get(owner, id);
            var metadata = writer.Rows("""
                SELECT r.updated,r.checkpoint_at,i.parent,i.visit FROM runs r LEFT JOIN invocations i ON i.child=r.id WHERE r.id=$0
                """, r => (Updated: r.GetString(0), Checkpoint: Text(r, 1), Parent: Text(r, 2), Visit: Text(r, 3)), id).Single();
            var terminal = BlockValue(id, "reply.operation");
            var operation = terminal == null ? (OperationalValue<JsonElement>?)null : JsonSerializer.Deserialize<OperationalValue<JsonElement>>(terminal, WorkflowDesign.Json);
            var resultCase = operation switch { OperationalFailure => "failure", OperationalCancelled => "cancelled", _ => run.State == "completed" ? "success" : null };
            JsonElement? failure = operation is OperationalFailure failed ? JsonSerializer.SerializeToElement(failed, JsonSerializerOptions.Web) : null;
            JsonElement? cancellation = operation is OperationalCancelled cancelled ? JsonSerializer.SerializeToElement(cancelled, JsonSerializerOptions.Web) : null;
            return new(id, run.Workflow, run.WorkflowVersion, run.State, run.CreatedAt, metadata.Updated, metadata.Checkpoint,
                metadata.Parent, metadata.Visit, run.Outcome, run.TypedResult.ValueKind != JsonValueKind.Undefined ? run.TypedResult : run.Result == null ? null : JsonSerializer.SerializeToElement(run.Result),
                run.Reason, accounting.UsageForRun(id), resultCase, failure, cancellation);
        }
    }

    public RecordPage<ExecutionRecord> Executions(string owner, string? after = null, int limit = 50, string? workflow = null, string? status = null)
    {
        if (limit is < 1 or > 100 || after?.Length > 128 || workflow?.Length > 128 || status?.Length > 32)
            throw new ApiError(422, "invalid_record_page");
        lock (writer.Sync)
        {
            var cursor = after == null ? long.MaxValue : Convert.ToInt64(writer.Scalar("SELECT rowid FROM runs WHERE owner=$0 AND id=$1", owner, after)
                ?? throw new ApiError(422, "invalid_record_cursor"));
            var ids = writer.Rows("""
                SELECT id FROM runs WHERE owner=$0 AND rowid<$1 AND ($2 IS NULL OR workflow=$2) AND ($3 IS NULL OR state=$3)
                ORDER BY rowid DESC LIMIT $4
                """, r => r.GetString(0), owner, cursor, workflow, status, limit + 1);
            return new(ids.Take(limit).Select(id => Execution(owner, id)).ToArray(), ids.Count > limit ? ids[limit - 1] : null);
        }
    }
}
