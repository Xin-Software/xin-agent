using Xin.Agent.Core;

namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore
{
    public RecordPage<ModelInvocationRecord> ModelInvocations(string owner, string run, string? after = null, int limit = 50)
    {
        lock (writer.Sync)
        {
            var cursor = RecordCursor(owner, run, "attempts", "id", after, limit);
            var rows = writer.Rows("""
                SELECT a.id,a.run,a.visit,a.block,a.state,a.started,a.settled,a.provider,a.model,
                    a.input_cap,a.output_cap,a.input,a.output,d.cached,d.reasoning,a.duration,a.finish,p.availability,q.availability
                FROM attempts a LEFT JOIN usage_detail d ON d.attempt=a.id LEFT JOIN model_evidence p ON p.attempt=a.id AND p.direction='request' LEFT JOIN model_evidence q ON q.attempt=a.id AND q.direction='response'
                WHERE a.run=$0 AND a.rowid>$1 ORDER BY a.rowid LIMIT $2
                """, r => new ModelInvocationRecord(r.GetString(0), r.GetString(1), Text(r, 2), Text(r, 3), r.GetString(4), r.GetString(5),
                    Text(r, 6), Text(r, 7), Text(r, 8), r.GetInt64(9), r.GetInt64(10), Integer(r, 11), Integer(r, 12), Integer(r, 13), Integer(r, 14),
                    r.IsDBNull(15) ? null : r.GetDouble(15), Text(r, 16), Text(r, 17) ?? "unavailable", Text(r, 18) ?? "unavailable"), run, cursor, limit + 1);
            return new(rows.Take(limit).ToArray(), rows.Count > limit ? rows[limit - 1].Id : null);
        }
    }

    public RecordPage<ToolInvocationRecord> ToolInvocations(string owner, string run, string? after = null, int limit = 50)
    {
        lock (writer.Sync)
        {
            Get(owner, run);
            if (limit is < 1 or > 100 || after?.Length > 128) throw new ApiError(422, "invalid_record_page");
            const string projection = """
                WITH tools AS (
                    SELECT c.id,c.run,c.visit,c.tool,c.status,c.started,c.settled,c.intent,c.done,
                        EXISTS(SELECT 1 FROM tool_approvals WHERE call=c.id) approved,c.result,r.state run_state,
                        'registered' kind,NULL child,NULL call_key,c.evidence_availability,c.model_attempt
                    FROM local_calls c JOIN runs r ON r.id=c.run WHERE c.run=$0
                    UNION ALL
                    SELECT i.child,i.parent,i.visit,i.binding,r.state,r.created,
                        CASE WHEN r.state IN ('completed','failed','cancelled') THEN r.updated END,
                        r.state!='queued',r.state IN ('completed','failed','cancelled'),0,NULL,r.state,
                        'workflow',i.child,substr(i.call_key,instr(i.call_key,'/')+1),'unavailable',i.model_attempt
                    FROM invocations i JOIN runs r ON r.id=i.child WHERE i.parent=$0 AND i.tool=1
                )
                """;
            var start = after == null ? null : writer.Scalar(projection + " SELECT started FROM tools WHERE id=$1", run, after) as string
                ?? throw new ApiError(422, "invalid_record_cursor");
            var rows = writer.Rows(projection + """
                 SELECT * FROM tools WHERE $1 IS NULL OR started>$2 OR (started=$2 AND id>$1)
                 ORDER BY started,id LIMIT $3
                """, r => new ToolInvocationRecord(r.GetString(0), r.GetString(1), Text(r, 2), Text(r, 3), r.GetString(4), r.GetString(5),
                    Text(r, 6), r.GetBoolean(7), r.GetBoolean(8) || !r.IsDBNull(6) && !r.GetBoolean(7) && !r.GetBoolean(9),
                    r.GetString(4) == "uncertain" || Text(r, 11) is "uncertain" or "interrupted" && !r.GetBoolean(8) && (r.GetBoolean(7) || r.GetBoolean(9)), r.GetBoolean(9),
                    r.GetString(15), r.GetString(12), Text(r, 13), Text(r, 14), Text(r, 16)), run, after, start, limit + 1);
            return new(rows.Take(limit).ToArray(), rows.Count > limit ? rows[limit - 1].Id : null);
        }
    }

    public ToolValueEvidence ToolEvidence(string owner, string run, string invocation)
    {
        lock (writer.Sync)
        {
            Get(owner, run);
            return writer.Rows("SELECT evidence_availability,result FROM local_calls WHERE run=$0 AND id=$1",
                r => new ToolValueEvidence(invocation, r.GetString(0), r.IsDBNull(1) ? null : System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(r.GetString(1))),
                run, invocation).SingleOrDefault() ?? throw new ApiError(404, "unknown_tool_invocation");
        }
    }

    // Table and key are compile-time call-site constants, never request values.
    private long RecordCursor(string owner, string run, string table, string key, string? after, int limit)
    {
        Get(owner, run);
        if (limit is < 1 or > 100 || after?.Length > 128) throw new ApiError(422, "invalid_record_page");
        return after == null ? 0 : Convert.ToInt64(writer.Scalar($"SELECT rowid FROM {table} WHERE run=$0 AND {key}=$1", run, after)
            ?? throw new ApiError(422, "invalid_record_cursor"));
    }
    private static string? Text(Microsoft.Data.Sqlite.SqliteDataReader r, int index) => r.IsDBNull(index) ? null : r.GetString(index);
    private static long? Integer(Microsoft.Data.Sqlite.SqliteDataReader r, int index) => r.IsDBNull(index) ? null : r.GetInt64(index);
}
