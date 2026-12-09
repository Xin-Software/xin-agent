namespace Xin.Agent.Service;

public sealed record RunSession(string SessionId, string Workflow, long Revision, ModelChoice? ModelProfile = null, string? WorkflowVersion = null)
{
    public object? Entry => WorkflowLibrary.Entry(WorkflowVersion);
    public bool Workspace => Workflow == "workspace-agent" || WorkflowLibrary.DesignFor(WorkflowVersion)?.Rows.Any(r => r.Tools?.Any(t => t is "list_files" or "read_file" or "write_file") == true) == true;
}

public sealed partial class RunStore
{
    public RunSession CreateSession(string owner, string workflow, string? modelProfile = null, string? draftVersion = null) => Write(() =>
    {
        var version = draftVersion ?? Catalog.Version(workflow);
        if (Convert.ToInt64(Scalar("SELECT count(*) FROM sessions")) >= 10000) throw new ApiError(429, "session_capacity");
        var allowed = Catalog.Choices(workflow, version);
        var profile = modelProfile == null ? (allowed.FirstOrDefault(p => p.Id == "default") ?? allowed.FirstOrDefault()) :
            allowed.SingleOrDefault(p => p.Id == modelProfile) ?? throw new ApiError(422, "model_profile_denied");
        var id = Guid.NewGuid().ToString("N");
        Exec("INSERT INTO sessions(id,owner,workflow) VALUES($0,$1,$2)", id, owner, workflow);
        Exec("INSERT INTO session_versions VALUES($0,$1)", id, version);
        if (profile != null) Exec("INSERT INTO session_models VALUES($0,$1)", id, System.Text.Json.JsonSerializer.Serialize(profile));
        return Session(owner, id);
    });

    public List<RunSession> Sessions(string owner)
    {
        lock (sync) return Rows("SELECT id,workflow,revision,profile,(SELECT version FROM session_versions WHERE session=sessions.id) FROM sessions LEFT JOIN session_models ON session=id WHERE owner=$0 ORDER BY sessions.rowid DESC LIMIT 100", ReadSession, owner);
    }

    public RunSession Session(string owner, string id)
    {
        lock (sync) return Rows("SELECT id,workflow,revision,profile,(SELECT version FROM session_versions WHERE session=sessions.id) FROM sessions LEFT JOIN session_models ON session=id WHERE owner=$0 AND id=$1", ReadSession, owner, id)
            .SingleOrDefault() ?? throw new ApiError(404, "unknown_session");
    }

    private static RunSession ReadSession(Microsoft.Data.Sqlite.SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetInt64(2), r.IsDBNull(3) ? null : System.Text.Json.JsonSerializer.Deserialize<ModelChoice>(r.GetString(3)), r.IsDBNull(4) ? null : r.GetString(4));

    public bool AllowsModel(string run, string alias)
    {
        lock (sync) return Scalar("SELECT workflow FROM runs WHERE id=$0", run) is string workflow &&
            Catalog.Models.Any(p => p.Id == alias && p.Workflows.Contains(workflow));
    }

    public ModelChoice? SessionModel(string run)
    {
        lock (sync)
        {
            var saved = Rows("SELECT profile,workflow,version FROM session_models JOIN runs USING(session) WHERE runs.id=$0",
                r => (Profile: r.GetString(0), Workflow: r.GetString(1), Version: r.GetString(2)), run).SingleOrDefault();
            if (saved.Profile == null) return null;
            var pinned = System.Text.Json.JsonSerializer.Deserialize<ModelChoice>(saved.Profile)!;
            if (!Catalog.Choices(saved.Workflow, saved.Version).Any(p => p.Id == pinned.Id && p.Revision == pinned.Revision))
            {
                SetReason(run, "model_profile_changed");
                throw new InvalidOperationException("model_profile_changed");
            }
            return pinned;
        }
    }

    public List<(bool User, string Text)> ChatHistory(string run)
    {
        lock (sync)
        {
            List<(bool, string)> messages = [];
            foreach (var turn in Rows("""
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
    private List<AnsweredQuestion> Answered(string run) => Rows("""
        SELECT description,answer FROM block_questions WHERE run=$0 AND state='resolved' ORDER BY rowid
        """, r => new AnsweredQuestion(r.GetString(0), r.GetString(1)), run);

    public object Transcript(string owner, string id)
    {
        lock (sync)
        {
            Session(owner, id);
            return Rows("""
                SELECT id,prompt,result,state,
                (SELECT json_group_array(label) FROM (SELECT j.type || COALESCE(' ' || json_extract(p.data,'$.tool'),'') AS label
                 FROM journal j LEFT JOIN payloads p ON p.run=j.run AND p.seq=j.seq WHERE j.run=t.id AND
                 (j.type LIKE 'tool.%' OR j.type LIKE 'interaction.%') ORDER BY j.seq LIMIT 32))
                FROM (SELECT rowid AS position,id,prompt,result,state FROM runs WHERE session=$0 AND owner=$1 ORDER BY rowid DESC LIMIT 16) t ORDER BY position
                """,
                r => new { runId = r.GetString(0), prompt = r.GetString(1), result = r.IsDBNull(2) ? null : r.GetString(2), state = r.GetString(3), activity = System.Text.Json.JsonSerializer.Deserialize<string[]>(r.GetString(4)), questions = Answered(r.GetString(0)) }, id, owner);
        }
    }

    public string? Default(string owner)
    {
        lock (sync) return Scalar("SELECT workflow FROM preferences WHERE owner=$0", owner) as string;
    }

    public string? SetDefault(string owner, string? workflow) => Write(() =>
    {
        if (workflow != null) Catalog.Version(workflow);
        Exec("INSERT INTO preferences VALUES($0,$1) ON CONFLICT(owner) DO UPDATE SET workflow=excluded.workflow", owner, workflow);
        return workflow;
    });

    public string? Checkpoint(string run, string binding)
    {
        lock (sync)
        {
            var checkpoint = Rows("""
                SELECT binding,checkpoint FROM sessions JOIN runs ON runs.session=sessions.id
                WHERE runs.id=$0 AND binding IS NOT NULL
                """, r => (Binding: r.GetString(0), Value: r.GetString(1)), run).SingleOrDefault();
            if (checkpoint.Binding != null && checkpoint.Binding != binding) throw new InvalidOperationException("incompatible_session");
            return checkpoint.Value;
        }
    }

    public void StageCheckpoint(string run, string binding, string value) => Write(() =>
    {
        if (System.Text.Encoding.UTF8.GetByteCount(value) > 65536) throw new InvalidOperationException("session_limit");
        return Exec("""
            INSERT OR REPLACE INTO session_updates(run,binding,checkpoint)
            SELECT id,$1,$2 FROM runs WHERE id=$0 AND session IS NOT NULL AND state='running'
            """, run, binding, value);
    });
}
