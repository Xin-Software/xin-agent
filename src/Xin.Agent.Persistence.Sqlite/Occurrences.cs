using System.Text.Json;
using Xin.Agent.Core;

namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore
{
    private void RecordOccurrenceSemantics(string run, string visit, string type, object data)
    {
        var payload = JsonSerializer.SerializeToElement(Catalog.Secrets.Redact(JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web)), JsonSerializerOptions.Web);
        if (type == "inference.bound")
            writer.Exec("UPDATE activity_occurrences SET binding=$2 WHERE run=$0 AND visit=$1", run, visit, payload.GetRawText());
        if (type == "block.routed" && payload.TryGetProperty("exit", out var outcome))
            writer.Exec("""
                UPDATE activity_occurrences SET outcomes=json_insert(outcomes,'$[#]',$2),
                    result_case=COALESCE(result_case,'success'),behavior=COALESCE(behavior,'executed')
                WHERE run=$0 AND visit=$1 AND NOT EXISTS(SELECT 1 FROM json_each(outcomes) WHERE value=$2)
                """, run, visit, outcome.GetString());
        if (type is "operation.cancellation_settled" or "cancellation.requested")
            writer.Exec("UPDATE activity_occurrences SET provenance=json_set(COALESCE(provenance,'{}'),$2,json($3)) WHERE run=$0 AND visit=$1",
                run, visit, type == "cancellation.requested" ? "$.cancellationRequest" : "$.cancellationSettlement", payload.GetRawText());
        if (type == "operation.recovering")
            writer.Exec("UPDATE activity_occurrences SET behavior='recovered',provenance=json_set(COALESCE(provenance,'{}'),'$.recovery',json($2)) WHERE run=$0 AND visit=$1", run, visit, payload.GetRawText());
        if (type == "operation.unsuccessful_inputs")
            writer.Exec("UPDATE activity_occurrences SET provenance=json_set(COALESCE(provenance,'{}'),'$.contributions',json($2)) WHERE run=$0 AND visit=$1", run, visit, payload.GetRawText());
    }

    public void RecordOperationalResult(string run, string visit, UnsuccessfulCase resultCase, bool produced, OperationalOrigin origin) => writer.Write(() =>
    {
        var kind = resultCase switch { UnsuccessfulCase.Failure => "failure", UnsuccessfulCase.Cancelled => "cancelled", _ => throw new ArgumentOutOfRangeException(nameof(resultCase)) };
        var payload = JsonSerializer.Serialize(Catalog.Secrets.Redact(JsonSerializer.SerializeToElement(new OriginObservation(origin), JsonSerializerOptions.Web)), JsonSerializerOptions.Web);
        var changed = writer.Exec("""
            UPDATE activity_occurrences SET result_case=$2,behavior=$3,
                provenance=json_set(COALESCE(provenance,'{}'),'$.origin',json($4)) WHERE run=$0 AND visit=$1
            """, run, visit, kind, produced ? "produced" : "propagated", payload);
        if (changed > 0) writer.Changed(run);
        return changed;
    });

    private const string OccurrenceColumns = "visit,run,block,title,number,status,result_case,behavior,outcomes,started,updated,completed,duration,activations,provenance,phases,binding";
    private static ActivityOccurrence ReadOccurrence(Microsoft.Data.Sqlite.SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetInt32(4),
        r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7),
        JsonSerializer.Deserialize<string[]>(r.GetString(8))!, r.GetString(9), r.GetString(10),
        r.IsDBNull(11) ? null : r.GetString(11), r.GetDouble(12), r.GetInt32(13),
        r.IsDBNull(14) ? null : JsonSerializer.Deserialize<OccurrenceProvenance>(r.GetString(14), JsonSerializerOptions.Web), JsonSerializer.Deserialize<BackgroundPhases>(r.GetString(15), JsonSerializerOptions.Web)!,
        r.IsDBNull(16) ? null : JsonSerializer.Deserialize<EffectiveModelBinding>(r.GetString(16), JsonSerializerOptions.Web));

    public RecordPage<ActivityOccurrence> Occurrences(string owner, string run, string? after = null, int limit = 50)
    {
        if (limit is < 1 or > 100 || after?.Length > 128) throw new ApiError(422, "invalid_record_page");
        lock (writer.Sync)
        {
            Get(owner, run);
            var cursor = after == null ? 0L : Convert.ToInt64(writer.Scalar("SELECT rowid FROM activity_occurrences WHERE run=$0 AND visit=$1", run, after)
                ?? throw new ApiError(422, "invalid_record_cursor"));
            var rows = writer.Rows($"SELECT {OccurrenceColumns} FROM activity_occurrences WHERE run=$0 AND rowid>$1 ORDER BY rowid LIMIT $2",
                ReadOccurrence, run, cursor, limit + 1);
            return new(rows.Take(limit).ToArray(), rows.Count > limit ? rows[limit - 1].Id : null);
        }
    }

    public ActivityOccurrence Occurrence(string owner, string run, string id)
    {
        lock (writer.Sync)
        {
            Get(owner, run);
            return writer.Rows($"SELECT {OccurrenceColumns} FROM activity_occurrences WHERE run=$0 AND visit=$1", ReadOccurrence, run, id)
                .SingleOrDefault() ?? throw new ApiError(404, "unknown_occurrence");
        }
    }
}
