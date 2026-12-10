using Xin.Agent.Core;
namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore
{
    public RunSession CreateSession(string owner, string workflow, string? modelProfile = null, string? draftVersion = null, string? workspaceId = null) => writer.Write(() =>
    {
        var version = draftVersion ?? Catalog.Version(workflow);
        if (Convert.ToInt64(writer.Scalar("SELECT count(*) FROM sessions")) >= 10000) throw new ApiError(429, "session_capacity");
        var allowed = Catalog.Choices(workflow, version);
        var profile = modelProfile == null ? (allowed.FirstOrDefault(p => p.Id == "default") ?? allowed.FirstOrDefault()) :
            allowed.SingleOrDefault(p => p.Id == modelProfile) ?? throw new ApiError(422, "model_profile_denied");
        var id = Guid.NewGuid().ToString("N");
        writer.Exec("INSERT INTO sessions(id,owner,workflow) VALUES($0,$1,$2)", id, owner, workflow);
        writer.Exec("INSERT INTO session_versions VALUES($0,$1)", id, version);
        if (workspaceId != null)
        {
            var environment = Catalog.Discover(owner).SingleOrDefault(r => r.Type == "workspace" && r.Id == workspaceId)
                ?? throw new ApiError(403, "workspace_unavailable");
            writer.Exec("INSERT INTO session_workspaces VALUES($0,$1,$2)", id, workspaceId, environment.Revision);
        }
        if (profile != null) writer.Exec("INSERT INTO session_models VALUES($0,$1)", id, System.Text.Json.JsonSerializer.Serialize(profile));
        return Session(owner, id);
    });

    private const string SessionColumns = """
        SELECT s.id,s.workflow,s.revision,m.profile,v.version,l.title,coalesce(l.archived,0), w.workspace
        FROM sessions s LEFT JOIN session_models m ON m.session=s.id
        LEFT JOIN session_workspaces w ON w.session=s.id LEFT JOIN session_versions v ON v.session=s.id LEFT JOIN session_labels l ON l.session=s.id
        """;

    public List<RunSession> Sessions(string owner) => Sessions(owner, false);

    public List<RunSession> Sessions(string owner, bool archived)
    {
        lock (writer.Sync) return writer.Rows(SessionColumns + " WHERE s.owner=$0 AND coalesce(l.archived,0)=$1 ORDER BY s.rowid DESC LIMIT 100", ReadSession, owner, archived);
    }

    public RunSession Session(string owner, string id)
    {
        lock (writer.Sync) return writer.Rows(SessionColumns + " WHERE s.owner=$0 AND s.id=$1", ReadSession, owner, id)
            .SingleOrDefault() ?? throw new ApiError(404, "unknown_session");
    }

    public RunSession LabelSession(string owner, string id, string? title, bool? archived) => writer.Write(() =>
    {
        var current = Session(owner, id);
        if (title != null)
        {
            if (title.Length > 96 || title.Any(char.IsControl)) throw new ApiError(422, "invalid_session_title");
            Catalog.Secrets.Reject(title);
        }
        writer.Exec("INSERT INTO session_labels VALUES($0,$1,$2) ON CONFLICT(session) DO UPDATE SET title=excluded.title,archived=excluded.archived",
            id, title?.Trim() ?? current.Title, archived ?? current.Archived);
        return Session(owner, id);
    });

    private RunSession ReadSession(Microsoft.Data.Sqlite.SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetInt64(2), r.IsDBNull(3) ? null : System.Text.Json.JsonSerializer.Deserialize<ModelChoice>(r.GetString(3)), r.IsDBNull(4) ? null : r.GetString(4))
    {
        Title = r.IsDBNull(5) ? null : r.GetString(5),
        Archived = r.GetBoolean(6),
        Entry = Catalog.Entry(r.IsDBNull(4) ? null : r.GetString(4)),
        WorkspaceId = r.IsDBNull(7) ? null : r.GetString(7),
        Workspace = r.GetString(1) == "workspace-agent" || Catalog.DesignFor(r.IsDBNull(4) ? null : r.GetString(4))?.Rows.Any(row => row.Tools?.Any(t => t is "list_files" or "read_file" or "write_file") == true) == true
    };

    public bool AllowsModel(string run, string alias)
    {
        lock (writer.Sync) return writer.Scalar("SELECT workflow FROM runs WHERE id=$0", run) is string workflow &&
            Catalog.Models.Any(p => p.Id == alias && p.Workflows.Contains(workflow));
    }

    public ModelChoice? SessionModel(string run)
    {
        lock (writer.Sync)
        {
            var saved = writer.Rows("SELECT profile,workflow,version FROM session_models JOIN runs USING(session) WHERE runs.id=$0",
                r => (Profile: r.GetString(0), Workflow: r.GetString(1), Version: r.GetString(2)), run).SingleOrDefault();
            if (saved.Profile == null) return null;
            var pinned = System.Text.Json.JsonSerializer.Deserialize<ModelChoice>(saved.Profile)!;
            if (!Catalog.Choices(saved.Workflow, saved.Version).Any(p => p.Id == pinned.Id && p.Revision == pinned.Revision))
            {
                accounting.SetReason(run, "model_profile_changed");
                throw new InvalidOperationException("model_profile_changed");
            }
            return pinned;
        }
    }

    public List<(bool User, string Text)> ChatHistory(string run)
    {
        lock (writer.Sync)
        {
            List<(bool, string)> messages = [];
            foreach (var turn in writer.Rows("""
                SELECT id,prompt,result FROM (SELECT rowid,id,prompt,result FROM runs WHERE session=(SELECT session FROM runs WHERE id=$0)
                AND id!=$0 AND state='completed' ORDER BY rowid DESC LIMIT 16) ORDER BY rowid
                """, r => (Run: r.GetString(0), Prompt: r.GetString(1), Result: r.IsDBNull(2) ? null : r.GetString(2)), run))
            {
                if (turn.Prompt.Length > 0) messages.Add((true, turn.Prompt));
                foreach (var question in Answered(turn.Run))
                {
                    messages.Add((false, question.Question)); messages.Add((true, question.Answer));
                }
                if (turn.Result != null) messages.Add((false, turn.Result));
            }
            return messages;
        }
    }
    private sealed record AnsweredQuestion(string Question, string Answer);
    private List<AnsweredQuestion> Answered(string run) => writer.Rows("""
        SELECT description,answer FROM block_questions WHERE run=$0 AND state='resolved' ORDER BY rowid
        """, r => new AnsweredQuestion(r.GetString(0), r.GetString(1)), run);

    public object Transcript(string owner, string id)
    {
        lock (writer.Sync)
        {
            Session(owner, id);
            return writer.Rows("""
                SELECT id,prompt,result,state,
                (SELECT json_group_array(label) FROM (SELECT j.type || COALESCE(' ' || json_extract(p.data,'$.tool'),'') AS label
                 FROM journal j LEFT JOIN payloads p ON p.run=j.run AND p.seq=j.seq WHERE j.run=t.id AND
                 (j.type LIKE 'tool.%' OR j.type LIKE 'interaction.%') ORDER BY j.seq LIMIT 32))
                , (SELECT CASE WHEN json_valid(body) THEN json_type(body,'$.customProperties.xinData') END FROM workflow_revisions WHERE version=t.version)
                FROM (SELECT rowid AS position,id,prompt,result,state,version FROM runs WHERE session=$0 AND owner=$1 ORDER BY rowid DESC LIMIT 16) t ORDER BY position
                """,
                r => new { runId = r.GetString(0), prompt = r.GetString(1), hasTypedResult = !r.IsDBNull(5) && !r.IsDBNull(2), result = r.IsDBNull(2) ? null : r.IsDBNull(5) ? (object)r.GetString(2) : System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(r.GetString(2)), state = r.GetString(3), activity = System.Text.Json.JsonSerializer.Deserialize<string[]>(r.GetString(4)), questions = Answered(r.GetString(0)) }, id, owner);
        }
    }

    public string? Default(string owner)
    {
        lock (writer.Sync) return writer.Scalar("SELECT workflow FROM preferences WHERE owner=$0", owner) as string;
    }

    public string? SetDefault(string owner, string? workflow) => writer.Write(() =>
    {
        if (workflow != null) Catalog.Version(workflow);
        writer.Exec("INSERT INTO preferences VALUES($0,$1) ON CONFLICT(owner) DO UPDATE SET workflow=excluded.workflow", owner, workflow);
        return workflow;
    });

    public string? Checkpoint(string run, string binding)
    {
        lock (writer.Sync)
        {
            var checkpoint = writer.Rows("""
                SELECT binding,checkpoint FROM sessions JOIN runs ON runs.session=sessions.id
                WHERE runs.id=$0 AND binding IS NOT NULL
                """, r => (Binding: r.GetString(0), Value: r.GetString(1)), run).SingleOrDefault();
            if (checkpoint.Binding != null && checkpoint.Binding != binding) throw new InvalidOperationException("incompatible_session");
            return checkpoint.Value;
        }
    }

    public void StageCheckpoint(string run, string binding, string value) => writer.Write(() =>
    {
        if (System.Text.Encoding.UTF8.GetByteCount(value) > 65536) throw new InvalidOperationException("session_limit");
        return writer.Exec("""
            INSERT OR REPLACE INTO session_updates(run,binding,checkpoint)
            SELECT id,$1,$2 FROM runs WHERE id=$0 AND session IS NOT NULL AND state='running'
            """, run, binding, value);
    });
}
