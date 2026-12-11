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
                    a.input_cap,a.output_cap,a.input,a.output,d.cached,d.reasoning,a.duration,a.finish,p.attempt
                FROM attempts a LEFT JOIN usage_detail d ON d.attempt=a.id LEFT JOIN model_prompts p ON p.attempt=a.id
                WHERE a.run=$0 AND a.rowid>$1 ORDER BY a.rowid LIMIT $2
                """, r => new ModelInvocationRecord(r.GetString(0), r.GetString(1), Text(r, 2), Text(r, 3), r.GetString(4), r.GetString(5),
                    Text(r, 6), Text(r, 7), Text(r, 8), r.GetInt64(9), r.GetInt64(10), Integer(r, 11), Integer(r, 12), Integer(r, 13), Integer(r, 14),
                    r.IsDBNull(15) ? null : r.GetDouble(15), Text(r, 16), r.IsDBNull(17) ? "unavailable" : "available"), run, cursor, limit + 1);
            return new(rows.Take(limit).ToArray(), rows.Count > limit ? rows[limit - 1].Id : null);
        }
    }

    public RecordPage<ToolInvocationRecord> ToolInvocations(string owner, string run, string? after = null, int limit = 50)
    {
        lock (writer.Sync)
        {
            var cursor = RecordCursor(owner, run, "local_calls", "id", after, limit);
            var rows = writer.Rows("""
                SELECT c.id,c.run,c.visit,c.tool,c.status,c.started,c.settled,c.intent,c.done,
                    EXISTS(SELECT 1 FROM tool_approvals WHERE call=c.id),c.result,(SELECT state FROM runs WHERE id=c.run) FROM local_calls c
                WHERE c.run=$0 AND c.rowid>$1 ORDER BY c.rowid LIMIT $2
                """, r => new ToolInvocationRecord(r.GetString(0), r.GetString(1), Text(r, 2), Text(r, 3), r.GetString(4), r.GetString(5),
                    Text(r, 6), r.GetBoolean(7), r.GetBoolean(8) || !r.IsDBNull(6) && !r.GetBoolean(7) && !r.GetBoolean(9), r.GetString(4) == "uncertain" || Text(r, 11) is "uncertain" or "interrupted" && !r.GetBoolean(8) && (r.GetBoolean(7) || r.GetBoolean(9)), r.GetBoolean(9),
                    r.IsDBNull(10) ? "unavailable" : "available"), run, cursor, limit + 1);
            return new(rows.Take(limit).ToArray(), rows.Count > limit ? rows[limit - 1].Id : null);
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
