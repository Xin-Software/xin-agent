using System.Diagnostics;
using Xin.Agent.Core;
using System.Text;
using System.Text.Json;

namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore
{
    private bool OperationAdmitted(string run) => InvocationPolicyCurrent(run) &&
        OperationScope.CanAdmit(run, writer.Scalar("SELECT state FROM runs WHERE id=$0", run) as string);

    public ExecutionPreviews Previews => Catalog.Previews;

    public string Workspace(string run)
    {
        lock (writer.Sync) return (string)writer.Scalar("SELECT COALESCE(session,id) FROM runs WHERE id=$0", run)!;
    }

    public string SelectedWorkspace(string run, bool write)
    {
        lock (writer.Sync)
        {
            var association = writer.Rows("SELECT w.workspace,w.revision FROM runs r JOIN session_workspaces w ON w.session=r.session WHERE r.id=$0",
                r => (Id: r.GetString(0), Revision: r.GetString(1)), TraceParent(run).Root).SingleOrDefault();
            if (association.Id == null) throw new InvalidOperationException("workspace_required");
            var resource = Catalog.Resources.SingleOrDefault(r => r.Type == "workspace" && r.Id == association.Id);
            if (resource?.Revision != association.Revision) throw new InvalidOperationException("workspace_revision_changed");
            DemandResource(run, "workspace", association.Id);
            if (write) DemandResource(run, "workspace-write", association.Id);
            return association.Id;
        }
    }

    public string BeginLocalCall(string run, string? toolName = null) => writer.Write(() => AdmitLocalCall(run, toolName));

    private string AdmitLocalCall(string run, string? toolName)
    {
        if (!OperationAdmitted(run) ||
            TreeToolAdmissions(run) >= Limits.Tools)
            throw new InvalidOperationException("tool_limit");
        var call = Guid.NewGuid().ToString("N");
        var occurrence = Catalog.CurrentBlock.Value;
        writer.Exec("INSERT INTO local_calls(id,run,intent,done,visit,tool,started,status,model_attempt) VALUES($0,$1,0,0,$2,$3,$4,'admitted',(SELECT id FROM attempts WHERE run=$1 AND visit=$2 ORDER BY rowid DESC LIMIT 1))", call, run, occurrence?.Run == run ? occurrence?.Visit : null, toolName, Now());
        writer.Changed(run);
        return call;
    }

    public void LocalIntent(string run, string call) => writer.Write(() =>
    {
        if (!OperationAdmitted(run) || writer.Exec("UPDATE local_calls SET intent=1,status='dispatched' WHERE run=$0 AND id=$1 AND done=0 AND intent=0", run, call) != 1)
            throw new InvalidOperationException("local_operation_uncertain");
        writer.Changed(run);
        return 0;
    });

    public void EndLocalCall(string run, string call, bool completed, object? evidence = null) => writer.Write(() =>
    {
        var original = captureEvidence && evidence != null ? JsonSerializer.SerializeToElement(evidence, JsonSerializerOptions.Web) : (JsonElement?)null;
        var body = original is { } value ? JsonSerializer.Serialize(Catalog.Secrets.Redact(value), JsonSerializerOptions.Web) : null;
        var availability = !captureEvidence ? "notCaptured" : body == null ? "unavailable"
            : Encoding.UTF8.GetByteCount(body) > 65536 ? "truncated" : body == original!.Value.GetRawText() ? "available" : "redacted";
        if (availability == "truncated") body = null;
        writer.Exec("""
            UPDATE local_calls SET done=$2,
                settled=CASE WHEN $2 OR (intent=0 AND NOT EXISTS(SELECT 1 FROM tool_approvals WHERE call=local_calls.id)) THEN $3 END,
                status=CASE WHEN $2 THEN 'completed' WHEN intent=1 OR EXISTS(SELECT 1 FROM tool_approvals WHERE call=local_calls.id) THEN 'uncertain' ELSE 'failed' END,result=$4,evidence_availability=$5
            WHERE run=$0 AND id=$1 AND done=0
            """, run, call, completed, Now(), body, availability);
        writer.Changed(run);
        return 0;
    });

    public void ReserveWorkspaceWrite(string run, string call, string workspace, int bytes) => writer.Write(() =>
    {
        if (SelectedWorkspace(run, true) != workspace || bytes is < 0 or > 8192)
            throw new InvalidOperationException("workspace_write_denied");
        writer.Exec("INSERT OR IGNORE INTO workspace_usage VALUES($0,0,0)", workspace);
        if (writer.Exec("UPDATE workspace_usage SET files=files+1,bytes=bytes+$1 WHERE workspace=$0 AND files<4096 AND bytes+$1<=16777216", workspace, bytes) != 1)
            throw new InvalidOperationException("workspace_write_quota");
        if (!OperationAdmitted(run) || writer.Exec("UPDATE local_calls SET intent=1,status='dispatched' WHERE run=$0 AND id=$1 AND done=0 AND intent=0", run, call) != 1)
            throw new InvalidOperationException("local_operation_uncertain");
        writer.Changed(run);
        return 0;
    });

    public bool LocalUncertain(string run)
    {
        lock (writer.Sync) return writer.Scalar("SELECT run FROM local_intents WHERE run=$0 AND done=0 UNION ALL SELECT run FROM local_calls WHERE run=$0 AND done=0 AND (intent=1 OR id IN (SELECT call FROM tool_approvals WHERE call IS NOT NULL))", run) != null;
    }
}
