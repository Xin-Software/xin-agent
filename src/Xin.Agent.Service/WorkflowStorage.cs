using System.Text.Json;

namespace Xin.Agent.Service;

public sealed record WorkflowDraft(string Id, long Revision, string? Basis, JsonElement Design);

internal sealed record DefinitionFile(string Id, string Version, string Body, string Path);

public sealed partial class RunStore
{
    private void InitializeWorkflows()
    {
        Exec(
            """
            CREATE TABLE IF NOT EXISTS session_versions(session TEXT PRIMARY KEY REFERENCES sessions(id),version TEXT NOT NULL);
            INSERT OR IGNORE INTO session_versions SELECT session,version FROM runs WHERE session IS NOT NULL ORDER BY created DESC;
            CREATE TABLE IF NOT EXISTS workflow_clock(tick INTEGER PRIMARY KEY AUTOINCREMENT);
            CREATE TABLE IF NOT EXISTS workflow_drafts(id TEXT PRIMARY KEY,revision INTEGER NOT NULL,basis TEXT,design TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS workflow_files(id TEXT PRIMARY KEY,version TEXT NOT NULL,path TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS workflow_revisions(version TEXT PRIMARY KEY,id TEXT NOT NULL,body TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS workflow_history(id TEXT NOT NULL,version TEXT NOT NULL,published TEXT NOT NULL,PRIMARY KEY(id,version));
            CREATE TABLE IF NOT EXISTS block_questions(id TEXT PRIMARY KEY,run TEXT REFERENCES runs(id),block TEXT,kind TEXT,title TEXT,description TEXT,options TEXT,state TEXT,answer TEXT,key TEXT,actor TEXT,created TEXT,expires TEXT);
            CREATE TABLE IF NOT EXISTS block_visits(run TEXT REFERENCES runs(id),visit TEXT PRIMARY KEY,block TEXT,title TEXT,number INTEGER,output TEXT);
            CREATE TABLE IF NOT EXISTS block_values(run TEXT REFERENCES runs(id),name TEXT,value TEXT,PRIMARY KEY(run,name));
            """
        );
    }

    internal void PinOlderSessions() =>
        Write(() =>
        {
            foreach (
                var (session, workflow) in Rows(
                    "SELECT id,workflow FROM sessions WHERE id NOT IN (SELECT session FROM session_versions)",
                    r => (r.GetString(0), r.GetString(1))
                )
            )
            {
                var version =
                    Catalog.Active.GetValueOrDefault(workflow)
                    ?? Catalog.Builtins.GetValueOrDefault(workflow);
                if (version != null)
                    Exec("INSERT INTO session_versions VALUES($0,$1)", session, version);
            }
            return 0;
        });

    internal int BeginVisit(string run, string visit, WorkflowRow row) =>
        Write(() =>
        {
            Exec(
                """
                INSERT OR IGNORE INTO block_visits SELECT $0,$1,$2,$3,COUNT(*)+1,NULL FROM block_visits WHERE run=$0 AND block=$2
                """,
                run,
                visit,
                row.Id,
                row.Title
            );
            return Convert.ToInt32(Scalar("SELECT number FROM block_visits WHERE visit=$0", visit));
        });

    internal void VisitOutput(string visit, string output) =>
        Write(() =>
            Exec(
                "UPDATE block_visits SET output=$1 WHERE visit=$0",
                visit,
                ProtectedValues.Redact(output)
            )
        );

    public object Visits(string owner, string run)
    {
        lock (sync)
        {
            Get(owner, run);
            return Rows(
                "SELECT visit,block,title,number,output FROM block_visits WHERE run=$0 ORDER BY rowid",
                r => new
                {
                    visit = r.GetString(0),
                    block = r.GetString(1),
                    title = r.GetString(2),
                    number = r.GetInt32(3),
                    output = r.IsDBNull(4) ? null : r.GetString(4),
                },
                run
            );
        }
    }

    internal List<DefinitionFile> Files()
    {
        lock (sync)
            return Rows(
                "SELECT f.id,f.version,r.body,f.path FROM workflow_files f JOIN workflow_revisions r USING(version)",
                r => new DefinitionFile(
                    r.GetString(0),
                    r.GetString(1),
                    r.GetString(2),
                    r.GetString(3)
                )
            );
    }

    internal List<(string Id, string Version, string Body)> Revisions()
    {
        lock (sync)
            return Rows(
                "SELECT id,version,body FROM workflow_revisions",
                r => (r.GetString(0), r.GetString(1), r.GetString(2))
            );
    }

    internal void RecordDefinition(DefinitionFile file, bool published) =>
        Write(() =>
        {
            Exec(
                "INSERT OR IGNORE INTO workflow_revisions VALUES($0,$1,$2)",
                file.Version,
                file.Id,
                file.Body
            );
            if (published)
            {
                Exec(
                    "INSERT OR REPLACE INTO workflow_files VALUES($0,$1,$2)",
                    file.Id,
                    file.Version,
                    file.Path
                );
                Exec(
                    "INSERT OR REPLACE INTO workflow_history VALUES($0,$1,$2)",
                    file.Id,
                    file.Version,
                    Now()
                );
            }
            return 0;
        });

    internal JsonElement PublishedBody(string id, string version)
    {
        lock (sync) return JsonSerializer.Deserialize<JsonElement>((string?)Scalar("SELECT body FROM workflow_revisions WHERE id=$0 AND version=$1", id, version) ?? throw new ApiError(404, "unknown_revision"));
    }

    internal List<string> HistoryVersions(string id)
    {
        lock (sync)
            return Rows(
                "SELECT version FROM workflow_history WHERE id=$0 ORDER BY published DESC",
                r => r.GetString(0),
                id
            );
    }

    internal void RemoveFile(string id) =>
        Write(() => Exec("DELETE FROM workflow_files WHERE id=$0", id));

    internal List<string> DraftIds()
    {
        lock (sync)
            return Rows(
                "SELECT id FROM workflow_drafts UNION SELECT id FROM workflow_history ORDER BY id",
                r => r.GetString(0)
            );
    }

    internal WorkflowDraft? Draft(string id)
    {
        lock (sync)
            return Rows(
                    "SELECT revision,basis,design FROM workflow_drafts WHERE id=$0",
                    r => new WorkflowDraft(
                        id,
                        r.GetInt64(0),
                        r.IsDBNull(1) ? null : r.GetString(1),
                        JsonSerializer.Deserialize<JsonElement>(r.GetString(2))
                    ),
                    id
                )
                .SingleOrDefault();
    }

    internal void DiscardDraft(string id, long revision) =>
        Write(() =>
        {
            if (Exec("DELETE FROM workflow_drafts WHERE id=$0 AND revision=$1", id, revision) != 1)
                throw new ApiError(409, "draft_changed");
            return 0;
        });

    internal WorkflowDraft SaveDraft(string id, long expected, string? basis, JsonElement design) =>
        Write(() =>
        {
            var current = Draft(id);
            if ((current?.Revision ?? 0) != expected)
                throw new ApiError(409, "draft_changed");
            Exec("INSERT INTO workflow_clock DEFAULT VALUES");
            var revision = Convert.ToInt64(Scalar("SELECT last_insert_rowid()"));
            Exec("DELETE FROM workflow_clock WHERE tick<$0", revision);
            Exec(
                "INSERT OR REPLACE INTO workflow_drafts VALUES($0,$1,$2,$3)",
                id,
                revision,
                basis,
                design.GetRawText()
            );
            return Draft(id)!;
        });
}
