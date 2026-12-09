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
                INSERT OR IGNORE INTO block_visits SELECT $0,$1,$2,$3,COUNT(*)+1,NULL FROM block_visits WHERE run=$0 AND block=$2
                """,
                run,
                visit,
                row.Id,
                row.Title
            );
            return Convert.ToInt32(writer.Scalar("SELECT number FROM block_visits WHERE visit=$0", visit));
        });

    public void VisitOutput(string visit, string output) =>
        writer.Write(() =>
            writer.Exec(
                "UPDATE block_visits SET output=$1 WHERE visit=$0",
                visit,
                Catalog.Secrets.Redact(output)
            )
        );

    public object Visits(string owner, string run)
    {
        lock (writer.Sync)
        {
            Get(owner, run);
            return writer.Rows(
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
}
