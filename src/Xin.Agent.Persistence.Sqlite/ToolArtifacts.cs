using Xin.Agent.Core;
using System.Text;

namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore
{
    public string StoreToolArtifact(string run, string call, string text) => writer.Write(() =>
    {
        Catalog.Secrets.Reject(text);
        var size = Encoding.UTF8.GetByteCount(text);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var root = TraceParent(run).Root;
        writer.Exec("DELETE FROM tool_artifacts WHERE expires<=$0", now);
        if (size > 131072 || Convert.ToInt64(writer.Scalar("SELECT coalesce(sum(size),0) FROM tool_artifacts WHERE root=$0", root)) + size > 524288 ||
            Convert.ToInt64(writer.Scalar("SELECT coalesce(sum(size),0) FROM tool_artifacts")) + size > 4194304)
            throw new InvalidOperationException("artifact_quota");
        if (writer.Exec("INSERT INTO tool_artifacts SELECT id,run,$2,$3,$4,$5 FROM local_calls WHERE id=$0 AND run=$1 AND done=0",
                call, run, root, now + 86400, text, size) != 1) throw new InvalidOperationException("unknown_tool_call");
        journal.Append(run, "artifact.created", new { artifact = call, bytes = size });
        return call;
    });

    public object ToolArtifacts(string owner, string run)
    {
        lock (writer.Sync)
        {
            Get(owner, run);
            return writer.Rows("SELECT id,size,expires FROM tool_artifacts WHERE run=$0 AND expires>$1 ORDER BY rowid", r =>
                new { id = r.GetString(0), bytes = r.GetInt32(1), expires = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(2)) }, run, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
    }

    public string ReadToolArtifact(string run, string id, int offset)
    {
        lock (writer.Sync)
            return System.Text.Json.JsonSerializer.Serialize(ArtifactPage(run, id, offset, 512));
    }

    public object ToolArtifact(string owner, string run, string id, long offset)
    {
        lock (writer.Sync)
        {
            Get(owner, run);
            return ArtifactPage(run, id, offset, 4096);
        }
    }

    private object ArtifactPage(string run, string id, long offset, int limit)
    {
        if (offset is < 0 or > 131072) throw new ApiError(422, "invalid_artifact_offset");
        return writer.Rows("SELECT substr(body,$3+1,$4),length(body) FROM tool_artifacts WHERE run=$0 AND id=$1 AND expires>$2",
                r => new { id, offset, text = r.GetString(0), characters = r.GetInt32(1), more = offset + limit < r.GetInt32(1) },
                run, id, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), offset, limit).SingleOrDefault() ?? throw new ApiError(404, "unknown_artifact");
    }
}
