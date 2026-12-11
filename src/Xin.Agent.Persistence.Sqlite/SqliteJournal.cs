using Xin.Agent.Core;
using System.Text.Json;

namespace Xin.Agent.Persistence.Sqlite;

internal sealed class SqliteJournal(SqliteWriteContext writer, Catalog catalog, bool captureEvidence)
{
    internal void Append(string id, string type, object? payload = null)
    {
        var block = catalog.CurrentBlock.Value;
        writer.Exec("INSERT INTO journal(run,seq,occurred,type,activity,occurrence) SELECT $0,COALESCE(MAX(seq),0)+1,$1,$2,$3,$4 FROM journal WHERE run=$0",
            id, DateTimeOffset.UtcNow.ToString("O"), type, block?.Run == id ? block?.Block : null, block?.Run == id ? block?.Visit : null);
        if (payload != null) Payload(id, payload);
    }

    internal void Payload(string run, object data)
    {
        if (!captureEvidence) return;
        writer.Exec("INSERT INTO payloads SELECT $0,MAX(seq),$1 FROM journal WHERE run=$0", run, JsonSerializer.Serialize(data, JsonSerializerOptions.Web));
    }
}
