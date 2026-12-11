using Xin.Agent.Core;
using System.Text.Json;

namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore
{
    private void InitializeWorkflows()
    {
        writer.Exec(
            """
            CREATE TABLE IF NOT EXISTS session_versions(session TEXT PRIMARY KEY REFERENCES sessions(id),version TEXT NOT NULL);
            INSERT OR IGNORE INTO session_versions SELECT session,version FROM runs WHERE session IS NOT NULL ORDER BY created DESC;
            CREATE TABLE IF NOT EXISTS session_variables(session TEXT NOT NULL REFERENCES sessions(id), name TEXT NOT NULL, value TEXT NOT NULL, PRIMARY KEY(session,name));
            CREATE TABLE IF NOT EXISTS workflow_clock(tick INTEGER PRIMARY KEY AUTOINCREMENT);
            CREATE TABLE IF NOT EXISTS workflow_drafts(id TEXT PRIMARY KEY,revision INTEGER NOT NULL,basis TEXT,design TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS workflow_files(id TEXT PRIMARY KEY,version TEXT NOT NULL,path TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS workflow_revisions(version TEXT PRIMARY KEY,id TEXT NOT NULL,body TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS workflow_history(id TEXT NOT NULL,version TEXT NOT NULL,published TEXT NOT NULL,PRIMARY KEY(id,version));
            CREATE TABLE IF NOT EXISTS block_questions(id TEXT PRIMARY KEY,run TEXT REFERENCES runs(id),block TEXT,kind TEXT,title TEXT,description TEXT,options TEXT,state TEXT,answer TEXT,key TEXT,actor TEXT,created TEXT,expires TEXT);
            CREATE TABLE IF NOT EXISTS activity_occurrences(run TEXT REFERENCES runs(id),visit TEXT PRIMARY KEY,block TEXT,title TEXT,number INTEGER,
                status TEXT NOT NULL DEFAULT 'running',result_case TEXT,behavior TEXT,outcomes TEXT NOT NULL DEFAULT '[]',
                started TEXT NOT NULL,updated TEXT NOT NULL,completed TEXT,duration REAL NOT NULL DEFAULT 0,
                activations INTEGER NOT NULL DEFAULT 0,provenance TEXT,binding TEXT,phases TEXT NOT NULL DEFAULT '{}');
            CREATE TABLE IF NOT EXISTS occurrence_evidence(visit TEXT REFERENCES activity_occurrences(visit),direction TEXT,port TEXT,
                availability TEXT NOT NULL,value TEXT,PRIMARY KEY(visit,direction,port));
            CREATE TABLE IF NOT EXISTS block_values(run TEXT REFERENCES runs(id),name TEXT,value TEXT,PRIMARY KEY(run,name));
            """
        );
    }

    public void PinOlderSessions() =>
        writer.Write(() =>
        {
            foreach (
                var (session, workflow) in writer.Rows(
                    "SELECT id,workflow FROM sessions WHERE id NOT IN (SELECT session FROM session_versions)",
                    r => (r.GetString(0), r.GetString(1))
                )
            )
            {
                var version =
                    Catalog.Active.GetValueOrDefault(workflow)
                    ?? Catalog.Builtins.GetValueOrDefault(workflow);
                if (version != null)
                    writer.Exec("INSERT INTO session_versions VALUES($0,$1)", session, version);
            }
            return 0;
        });

    public int BeginVisit(string run, string visit, WorkflowRow row) =>
        writer.Write(() =>
        {
            writer.Exec(
                """
                INSERT INTO activity_occurrences(run,visit,block,title,number,started,updated)
                SELECT $0,$1,$2,$3,COUNT(*)+1,$4,$4 FROM activity_occurrences WHERE run=$0 AND block=$2
                ON CONFLICT(visit) DO UPDATE SET title=excluded.title
                """,
                run,
                visit,
                row.Id,
                row.Title,
                Now()
            );
            return Convert.ToInt32(writer.Scalar("SELECT number FROM activity_occurrences WHERE visit=$0", visit));
        });

    public void VisitInput(string visit, string field, string value) => CaptureValue(visit, "input", field, value);

    public void VisitOutput(string visit, string output) => CaptureValue(visit, "output", "result", output);

    private void CaptureValue(string visit, string direction, string port, string value) => writer.Write(() =>
    {
        var redacted = captureEvidence ? Catalog.Secrets.Redact(value) : null;
        var truncated = redacted != null && System.Text.Encoding.UTF8.GetByteCount(redacted) > 65536;
        var retained = truncated ? null : redacted;
        var availability = !captureEvidence ? "notCaptured" : truncated ? "truncated" : retained == value ? "available" : "redacted";
        return writer.Exec("""
            INSERT INTO occurrence_evidence VALUES($0,$1,$2,$3,$4)
            ON CONFLICT(visit,direction,port) DO UPDATE SET availability=excluded.availability,value=excluded.value
            """, visit, direction, port, availability, retained);
    });

    public ValueEvidence EvidenceValue(string owner, string run, string occurrence, string direction, string port)
    {
        if (direction is not ("input" or "output") || port.Length is < 1 or > 128) throw new ApiError(422, "invalid_evidence_reference");
        lock (writer.Sync)
        {
            Occurrence(owner, run, occurrence);
            return writer.Rows("SELECT availability,value FROM occurrence_evidence WHERE visit=$0 AND direction=$1 AND port=$2",
                r => new ValueEvidence(occurrence, port, direction, r.GetString(0), r.IsDBNull(1) ? null : JsonSerializer.Deserialize<JsonElement>(r.GetString(1))),
                occurrence, direction, port).SingleOrDefault() ?? new(occurrence, port, direction, "unavailable", null);
        }
    }

    public void ExpireEvidence(string owner, string run) => writer.Write(() =>
    {
        var execution = Get(owner, run);
        if (execution.State is not ("completed" or "failed" or "cancelled") || Ambiguous(run))
            throw new ApiError(409, "execution_evidence_protected");
        writer.Exec("UPDATE occurrence_evidence SET availability='expired',value=NULL WHERE visit IN (SELECT visit FROM activity_occurrences WHERE run=$0)", run);
        writer.Exec("UPDATE local_calls SET result=NULL WHERE run=$0", run);
        writer.Exec("DELETE FROM model_prompts WHERE attempt IN (SELECT id FROM attempts WHERE run=$0)", run);
        writer.Exec("DELETE FROM payloads WHERE run=$0", run);
        return 0;
    });

    public object Visits(string owner, string run)
    {
        lock (writer.Sync)
        {
            var record = Get(owner, run);
            var typed = Catalog.UsesTypedData(record.WorkflowVersion);
            object? Value(Microsoft.Data.Sqlite.SqliteDataReader reader, int index)
            {
                if (reader.IsDBNull(index)) return null;
                var value = reader.GetString(index);
                return typed ? JsonSerializer.Deserialize<JsonElement>(value) : value;
            }
            return writer.Rows(
                "SELECT v.visit,block,title,number,z.value,i.value,o.value FROM activity_occurrences v LEFT JOIN occurrence_evidence i ON i.visit=v.visit AND i.direction='input' AND i.port='input' LEFT JOIN occurrence_evidence o ON o.visit=v.visit AND o.direction='input' AND o.port='operand' LEFT JOIN occurrence_evidence z ON z.visit=v.visit AND z.direction='output' AND z.port='result' WHERE run=$0 ORDER BY v.rowid",
                r => new
                {
                    visit = r.GetString(0),
                    block = r.GetString(1),
                    title = r.GetString(2),
                    number = r.GetInt32(3),
                    typed,
                    hasInput = !r.IsDBNull(5),
                    hasOperand = !r.IsDBNull(6),
                    hasOutput = !r.IsDBNull(4),
                    input = Value(r, 5),
                    operand = Value(r, 6),
                    output = Value(r, 4),
                },
                run
            );
        }
    }
}
