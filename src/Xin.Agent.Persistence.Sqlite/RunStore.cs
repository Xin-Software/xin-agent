using Xin.Agent.Core;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore : IDisposable, IRunAdmission, ISessionStore, IExecutionJournal, IHumanInteractions, IRunDispatch, IBlockState, IResourceUse, IToolOperations
{
    private readonly SqliteConnection db;
    private readonly SqliteWriteContext writer;
    private readonly SqliteJournal journal;
    private readonly SqliteAccounting accounting;
    public IResourceAccounting Accounting => accounting;
    public IWorkflowDefinitions Definitions { get; }
    private readonly SemaphoreSlim wake = new(0, 8);
    internal const int SupportedSchema = 3;
    private const string Columns = "id,workflow,version,state,created,result,session,CASE WHEN result IS NOT NULL AND version GLOB 'local-*' THEN (SELECT CASE WHEN json_valid(body) THEN json_type(body,'$.customProperties.xinData') END FROM workflow_revisions WHERE version=runs.version) END,(SELECT value FROM block_values WHERE run=runs.id AND name='reply.outcome' AND runs.state='completed')";
    private const string DecisionColumns = "i.id,i.run,i.revision,i.state,i.response,i.expires,COALESCE((SELECT kind FROM run_gates WHERE run=i.run),r.workflow),substr(r.prompt,1,512),r.created";

    public Catalog Catalog { get; }
    private ActiveRunRegistry Active { get; }
    public ExecutionLimits Limits { get; }

    public RunStore(string path, ExecutionLimits? limits = null, int databaseMiB = 512, Catalog? catalog = null, ActiveRunRegistry? active = null)
    {
        Active = active ?? new();
        Catalog = catalog ?? new();
        Limits = limits ?? new ExecutionLimits();
        db = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        if (databaseMiB is < 1 or > 16384) throw new InvalidDataException("Application database limit must be 1 to 16384 MiB");
        db.Open();
        writer = new(db);
        journal = new(writer, Catalog);
        accounting = new(writer, journal, Limits, InvocationPolicyCurrent, Catalog);
        Definitions = new SqliteWorkflowDefinitions(writer);
        var pages = databaseMiB * 1048576L / Convert.ToInt64(writer.Scalar("PRAGMA page_size"));
        if (Convert.ToInt64(writer.Scalar($"PRAGMA max_page_count={pages}")) > pages)
            throw new InvalidDataException("Application database already exceeds configured limit");
        writer.Exec("PRAGMA journal_mode=WAL");
        writer.Exec("PRAGMA foreign_keys=ON");
        if (Convert.ToInt32(writer.Scalar("PRAGMA user_version")) > SupportedSchema)
            throw new InvalidOperationException("Unsupported application database version");
        var schema = Convert.ToInt32(writer.Scalar("PRAGMA user_version"));
        if (schema == 0) writer.Write(() => writer.Exec("""
            CREATE TABLE IF NOT EXISTS runs(id TEXT PRIMARY KEY, owner TEXT NOT NULL, key TEXT NOT NULL,
              workflow TEXT NOT NULL, version TEXT NOT NULL, prompt TEXT NOT NULL, state TEXT NOT NULL,
              created TEXT NOT NULL, result TEXT, UNIQUE(owner,key));
            CREATE INDEX IF NOT EXISTS ready ON runs(state,created);
            CREATE TABLE IF NOT EXISTS journal(run TEXT REFERENCES runs(id), seq INTEGER, occurred TEXT NOT NULL,
              type TEXT NOT NULL, PRIMARY KEY(run,seq));
            CREATE TABLE IF NOT EXISTS interactions(id TEXT PRIMARY KEY, run TEXT UNIQUE REFERENCES runs(id),
              revision INTEGER NOT NULL, state TEXT NOT NULL, expires TEXT NOT NULL, response TEXT, key TEXT, actor TEXT);
            PRAGMA user_version=1;
            """));
        if (schema < 2) writer.Write(() => writer.Exec("""
            ALTER TABLE runs ADD COLUMN session TEXT REFERENCES sessions(id);
            CREATE TABLE sessions(id TEXT PRIMARY KEY,owner TEXT NOT NULL,workflow TEXT NOT NULL,revision INTEGER NOT NULL DEFAULT 0,
                binding TEXT,checkpoint TEXT);
            CREATE TABLE session_updates(run TEXT PRIMARY KEY REFERENCES runs(id),binding TEXT NOT NULL,checkpoint TEXT NOT NULL);
            CREATE TABLE preferences(owner TEXT PRIMARY KEY,workflow TEXT);
            PRAGMA user_version=2;
            """));
        if (schema < 3) writer.Write(() => writer.Exec("""
            ALTER TABLE journal ADD COLUMN activity TEXT;
            ALTER TABLE journal ADD COLUMN occurrence TEXT;
            PRAGMA user_version=3;
            """));
        writer.Exec("CREATE TABLE IF NOT EXISTS resolutions(run TEXT NOT NULL REFERENCES runs(id),type TEXT NOT NULL,id TEXT NOT NULL,revision TEXT NOT NULL)");
        writer.Exec("CREATE INDEX IF NOT EXISTS resolutions_run ON resolutions(run)");
        writer.Exec("CREATE TABLE IF NOT EXISTS proposed_calls(run TEXT PRIMARY KEY REFERENCES runs(id),call TEXT NOT NULL,result TEXT)");
        writer.Exec("CREATE TABLE IF NOT EXISTS inbox(event TEXT PRIMARY KEY,run TEXT UNIQUE REFERENCES runs(id),value TEXT NOT NULL,digest TEXT NOT NULL)");
        writer.Exec("CREATE TABLE IF NOT EXISTS external(run TEXT PRIMARY KEY REFERENCES runs(id),key TEXT UNIQUE NOT NULL,revision TEXT NOT NULL,remote TEXT,value TEXT,polls INTEGER NOT NULL,due TEXT NOT NULL)");
        writer.Exec("CREATE TABLE IF NOT EXISTS callbacks(event TEXT PRIMARY KEY,run TEXT NOT NULL REFERENCES runs(id),digest TEXT NOT NULL)");
        writer.Exec("CREATE TABLE IF NOT EXISTS local_intents(run TEXT PRIMARY KEY REFERENCES runs(id),done INTEGER NOT NULL)");
        writer.Exec("CREATE TABLE IF NOT EXISTS live_grants(run TEXT PRIMARY KEY REFERENCES runs(id), interaction TEXT UNIQUE NOT NULL,digest TEXT NOT NULL,consumed INTEGER NOT NULL)");
        writer.Exec("CREATE TABLE IF NOT EXISTS admissions(run TEXT PRIMARY KEY REFERENCES runs(id),fingerprint TEXT NOT NULL)");
        writer.Exec("CREATE TABLE IF NOT EXISTS external_failures(run TEXT PRIMARY KEY REFERENCES runs(id))");
        writer.Exec("CREATE TABLE IF NOT EXISTS annotations(run TEXT REFERENCES runs(id),seq INTEGER,actor TEXT NOT NULL,note TEXT NOT NULL,PRIMARY KEY(run,seq))");
        writer.Exec("CREATE TABLE IF NOT EXISTS children(child TEXT PRIMARY KEY,run TEXT NOT NULL REFERENCES runs(id),occurrence TEXT NOT NULL,version TEXT NOT NULL,UNIQUE(run,occurrence))");
        writer.Exec("CREATE TABLE IF NOT EXISTS policies(run TEXT PRIMARY KEY REFERENCES runs(id), revision TEXT NOT NULL)");
        writer.Exec("CREATE TEMP TABLE dispatching(run TEXT PRIMARY KEY)");
        writer.Exec("CREATE TABLE IF NOT EXISTS reasons(run TEXT PRIMARY KEY REFERENCES runs(id),reason TEXT NOT NULL)");
        writer.Exec("CREATE TABLE IF NOT EXISTS remote_checkpoints(run TEXT PRIMARY KEY REFERENCES runs(id),checkpoint TEXT)");
        writer.Exec("CREATE TABLE IF NOT EXISTS local_calls(id TEXT PRIMARY KEY,run TEXT REFERENCES runs(id),intent INTEGER NOT NULL,done INTEGER NOT NULL)");
        writer.Exec("CREATE TABLE IF NOT EXISTS payloads(run TEXT NOT NULL,seq INTEGER NOT NULL,data TEXT NOT NULL,PRIMARY KEY(run,seq),FOREIGN KEY(run,seq) REFERENCES journal(run,seq))");
        writer.Exec("CREATE TABLE IF NOT EXISTS metrics(run TEXT REFERENCES runs(id),name TEXT NOT NULL,value REAL NOT NULL,seq INTEGER NOT NULL,PRIMARY KEY(run,seq))");
        writer.Exec("CREATE TABLE IF NOT EXISTS external_decisions(run TEXT REFERENCES runs(id),key TEXT NOT NULL,checkpoint TEXT NOT NULL,digest TEXT NOT NULL,operation TEXT NOT NULL,outcome TEXT NOT NULL,PRIMARY KEY(run,key),UNIQUE(run,checkpoint))");
        writer.Exec("CREATE TABLE IF NOT EXISTS run_gates(run TEXT PRIMARY KEY REFERENCES runs(id),activity TEXT NOT NULL,kind TEXT NOT NULL)");
        writer.Exec("CREATE TABLE IF NOT EXISTS remote_cancellations(run TEXT PRIMARY KEY REFERENCES runs(id))");
        writer.Exec("CREATE TABLE IF NOT EXISTS session_providers(session TEXT REFERENCES sessions(id),provider TEXT,revision TEXT NOT NULL,PRIMARY KEY(session,provider))");
        writer.Exec("CREATE TABLE IF NOT EXISTS session_labels(session TEXT PRIMARY KEY REFERENCES sessions(id), title TEXT, archived INTEGER NOT NULL DEFAULT 0)");
        writer.Exec("CREATE TABLE IF NOT EXISTS session_models(session TEXT PRIMARY KEY REFERENCES sessions(id),profile TEXT NOT NULL)");
        writer.Exec("CREATE TABLE IF NOT EXISTS resource_scopes(run TEXT REFERENCES runs(id),block TEXT,grants TEXT NOT NULL,PRIMARY KEY(run,block))");
        writer.Exec("CREATE TABLE IF NOT EXISTS session_workspaces(session TEXT PRIMARY KEY REFERENCES sessions(id),workspace TEXT NOT NULL,revision TEXT NOT NULL)");
        writer.Exec("CREATE TABLE IF NOT EXISTS workspace_usage(workspace TEXT PRIMARY KEY,files INTEGER NOT NULL,bytes INTEGER NOT NULL)");
        writer.Exec("CREATE TABLE IF NOT EXISTS tool_artifacts(id TEXT PRIMARY KEY REFERENCES local_calls(id),run TEXT REFERENCES runs(id),root TEXT NOT NULL,expires INTEGER NOT NULL,body TEXT NOT NULL,size INTEGER NOT NULL)");
        writer.Exec("CREATE INDEX IF NOT EXISTS tool_artifacts_run ON tool_artifacts(run)");
        writer.Exec("CREATE TABLE IF NOT EXISTS tool_approvals(visit TEXT PRIMARY KEY REFERENCES block_questions(id),digest TEXT NOT NULL,call TEXT UNIQUE REFERENCES local_calls(id))");
        InitializeInvocations();
        InitializeWorkflows();
        accounting.InitializeUsage();
    }



    public bool PolicyCurrent(Run run)
    {
        lock (writer.Sync) return InvocationPolicyCurrent(run.RunId) && (Catalog.Builtins.GetValueOrDefault(run.Workflow) == run.WorkflowVersion || Catalog.Known(run.WorkflowVersion)) &&
            writer.Scalar("SELECT revision FROM policies WHERE run=$0", run.RunId) as string == Catalog.PolicyRevision;
    }

    public Run? Prior(string owner, string key, string fingerprint)
    {
        lock (writer.Sync)
        {
            var prior = writer.Rows("SELECT runs.id,fingerprint FROM admissions JOIN runs ON admissions.run=runs.id WHERE owner=$0 AND key=$1",
                r => (Run: r.GetString(0), Fingerprint: r.GetString(1)), owner, key).SingleOrDefault();
            if (prior.Run == null) return null;
            if (prior.Fingerprint != fingerprint) throw new ApiError(409, "idempotency_conflict");
            return Get(owner, prior.Run);
        }
    }

    public Run Admit(string owner, Submission input) => writer.Write(() =>
    {
        if (Prior(owner, input.Key, input.Fingerprint) is { } original) return original;
        var prior = writer.Rows("SELECT id,workflow,version,prompt,session FROM runs WHERE owner=$0 AND key=$1", r =>
            (Id: r.GetString(0), Workflow: r.GetString(1), Version: r.GetString(2), Prompt: r.GetString(3), Session: r.IsDBNull(4) ? null : r.GetString(4)), owner, input.Key);
        if (prior.Count != 0)
        {
            var p = prior[0];
            if (p.Workflow != input.Workflow || p.Version != input.Version || p.Prompt != input.Prompt || p.Session != input.SessionId)
                throw new ApiError(409, "idempotency_conflict");
            return Get(owner, p.Id);
        }
        if (Convert.ToInt64(writer.Scalar("SELECT count(*) FROM runs WHERE state IN ('queued','running','resuming','suspended','cancelling')")) >= 256)
            throw new ApiError(429, "capacity");
        if (Convert.ToInt64(writer.Scalar("SELECT count(*) FROM runs")) >= 10000)
            throw new ApiError(429, "retained_run_capacity");
        if (input.SessionId != null && Convert.ToInt64(writer.Scalar("SELECT count(*) FROM runs WHERE session=$0 AND state IN ('running','queued','resuming','suspended','cancelling','uncertain')", input.SessionId)) != 0)
            throw new ApiError(409, "session_busy");
        if (input.SessionId != null)
        {
            var session = Session(owner, input.SessionId);
            if (session.Workflow != input.Workflow || session.WorkflowVersion != null && session.WorkflowVersion != input.Version)
                throw new ApiError(409, "session_workflow_mismatch");
        }
        return InsertRun(owner, input);
    });

    private Run InsertRun(string owner, Submission input)
    {
        var id = Guid.NewGuid().ToString("N");
        writer.Exec("INSERT INTO runs VALUES($0,$1,$2,$3,$4,$5,'queued',$6,NULL,$7)", id, owner, input.Key,
            input.Workflow, input.Version, input.Prompt, Now(), input.SessionId);
        if (input.SessionId != null)
            writer.Exec("INSERT INTO block_values(run,name,value) SELECT $0,name,value FROM session_variables WHERE session=$1", id, input.SessionId);
        if (Catalog.DesignFor(input.Version) is { Data: { } data } graph)
        {
            if (graph.Callable != null)
            {
                var value = graph.Callable.Input.Type == "string" ? JsonSerializer.Serialize(input.Prompt) : input.Prompt;
                writer.Exec("INSERT INTO block_values VALUES($0,'input',$1)", id, value);
            }
            foreach (var variable in data.Variables.Where(v => v.InitialValue.ValueKind != JsonValueKind.Undefined && (!graph.UsesExplicitScheduling || v.Scope == "session")))
                writer.Exec("INSERT OR IGNORE INTO block_values(run,name,value) VALUES($0,$1,$2)", id, variable.Key, variable.InitialValue.GetRawText());
        }
        if (Catalog.Revision(input.Version)?.Gate is { } gate)
            writer.Exec("INSERT INTO run_gates VALUES($0,$1,$2)", id, gate.Activity, gate.Kind);
        if (Catalog.SubjectGrants(owner) is { } grants) SaveScope(id, "", grants);
        writer.Exec("INSERT INTO admissions VALUES($0,$1)", id, input.Fingerprint);
        writer.Exec("INSERT INTO policies VALUES($0,$1)", id, Catalog.PolicyRevision);
        journal.Append(id, "execution.queued", new { input.Workflow, workflowVersion = input.Version, input.SessionId });
        writer.AfterCommit(Wake);
        return Get(owner, id);
    }

    public Run Get(string owner, string id)
    {
        lock (writer.Sync)
        {
            var run = writer.Rows($"SELECT {Columns} FROM runs WHERE id=$0 AND owner=$1", ReadRun, id, owner)
                .SingleOrDefault() ?? throw new ApiError(404, "unknown_run");
            return run with { Reason = writer.Scalar("SELECT reason FROM reasons WHERE run=$0", id) as string };
        }
    }

    public List<Run> List(string owner)
    {
        lock (writer.Sync)
            return writer.Rows($"SELECT {Columns} FROM runs WHERE owner=$0 ORDER BY created DESC LIMIT 100", ReadRun, owner);
    }

    public List<JournalEvent> Events(string owner, string id, long after, bool replay = true, string? eventType = null, string? activity = null, TraceFilter? filter = null)
    {
        lock (writer.Sync)
        {
            var run = Get(owner, id);
            var traceId = TraceParent(id).Root;
            var latest = Convert.ToInt64(writer.Scalar("SELECT COALESCE(MAX(seq),0) FROM journal WHERE run=$0", id));
            if (after > latest) throw new ApiError(422, "cursor_ahead");
            var earliest = Math.Max(1, latest - 127);
            if (replay && after < earliest - 1) throw new ReplayGap(earliest);
            if ((filter?.Workflow != null && filter.Workflow != run.Workflow) ||
                (filter?.WorkflowVersion != null && filter.WorkflowVersion != run.WorkflowVersion)) return [];
            return writer.Rows("""
                SELECT seq,occurred,type,activity,occurrence,COALESCE(data,'{}')
                FROM journal LEFT JOIN payloads USING(run,seq)
                WHERE run=$0 AND seq>$1 AND ($2 IS NULL OR type=$2) AND ($3 IS NULL OR activity=$3)
                AND ($4 IS NULL OR occurred>=$4) AND ($5 IS NULL OR occurred<=$5)
                AND ($6 IS NULL OR (type='resource.resolved' AND json_extract(data,'$.id')=$6))
                AND ($7 IS NULL OR substr(type,instr(type,'.')+1)=$7)
                ORDER BY seq LIMIT 64
                """,
                r => new JournalEvent($"{id}/{r.GetInt64(0)}", id, r.GetInt64(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), JsonSerializer.Deserialize<JsonElement>(r.GetString(5))) { TraceId = traceId }, id, after, eventType, activity, filter?.From, filter?.Until, filter?.ResourceId, filter?.Outcome);
        }
    }

    public Run Cancel(string owner, string id)
    {
        var result = CancelStored(owner, id);
        if (result.State == "cancelling") Active.Signal(id);
        return result;
    }

    private Run CancelStored(string owner, string id) => writer.Write(() =>
    {
        var run = Get(owner, id);
        if (run.State is "queued" or "running" or "resuming" or "suspended")
        {
            Change(id, run.State == "queued" ? "cancelled" : "cancelling");
            CloseInteraction(id, "cancelled");
        }
        return Get(owner, id);
    });

    public List<Decision> Interactions(string? owner, string? id = null, string? run = null)
    {
        lock (writer.Sync)
            return writer.Rows($"SELECT {DecisionColumns} FROM interactions i JOIN runs r ON r.id=i.run WHERE ($0 IS NULL OR r.owner=$0) AND ($1 IS NULL OR i.id=$1) AND ($2 IS NULL OR i.run IN (SELECT child FROM run_tree WHERE ancestor=$2)) ORDER BY (i.state='pending') DESC,r.created DESC LIMIT 256",
                ReadDecision, owner, id, run).Concat(Questions(owner, id, run)).OrderByDescending(i => i.State == "pending").ThenBy(i => i.CreatedAt).ToList();
    }

    public Decision Respond(string? owner, string actor, string id, string response, long revision, string key) => writer.Write(() =>
    {
        Catalog.Secrets.Reject(response);
        var interaction = Interactions(owner, id).SingleOrDefault() ?? throw new ApiError(404, "unknown_interaction");
        if (interaction.Question != null)
        {
            if (interaction.State == "resolved" && interaction.Response == response && revision == 1 && writer.Scalar("SELECT key FROM block_questions WHERE id=$0 AND actor=$1", id, actor) as string == key) return interaction;
            if (interaction.State != "pending" || revision != 1 || DateTimeOffset.Parse(interaction.ExpiresAt) <= DateTimeOffset.UtcNow) throw new ApiError(409, "interaction_closed_or_stale");
            if (interaction.ResponseSchema is { } schema)
            {
                if (response.Length > 8192) throw new ApiError(422, "response_limit");
                try { ValueSchema.Compile(schema).Validate(JsonSerializer.Deserialize<JsonElement>(response), "response"); }
                catch (Exception e) when (e is InvalidDataException or JsonException) { throw new ApiError(422, "Response does not match its declared schema."); }
            }
            if (interaction.Options.Length != 0 && !interaction.Options.Contains(response)) throw new ApiError(422, "invalid_choice");
            writer.Exec("UPDATE block_questions SET answer=$1,state='resolved',key=$2,actor=$3 WHERE id=$0", id, response, key, actor);
            journal.Append(interaction.RunId, "interaction.resolved", new { interactionId = id, actor });
            if ((string?)writer.Scalar("SELECT state FROM runs WHERE id=$0", interaction.RunId) == "suspended") Change(interaction.RunId, "resuming");
            return Questions(owner, id, null).Single();
        }
        if (interaction.State == "resolved" && interaction.Response == response && revision == interaction.Revision - 1 &&
            writer.Scalar("SELECT key FROM interactions WHERE id=$0 AND actor=$1", id, actor) as string == key)
            return interaction;
        if (interaction.State != "pending" || revision != interaction.Revision || DateTimeOffset.Parse(interaction.ExpiresAt) <= DateTimeOffset.UtcNow)
            throw new ApiError(409, "interaction_closed_or_stale");
        if (interaction.Options.Length > 0 && !interaction.Options.Contains(response)) throw new ApiError(422, "invalid_choice");
        writer.Exec("UPDATE interactions SET state='resolved',revision=revision+1,response=$1,key=$2,actor=$3 WHERE id=$0", id, response, key, actor);
        journal.Append(interaction.RunId, "interaction.resolved", new { interactionId = id, actor });
        if (interaction.Kind != "live-agent") Change(interaction.RunId, interaction.Kind == "confirm" && response == "reject" ? "cancelling" : "resuming");
        return Interactions(owner, id).Single();
    });

    public (Run Run, string Prompt)? Next() => writer.Write<(Run, string)?>(() =>
    {
        foreach (var run in writer.Rows("SELECT id,state FROM runs WHERE created<$0 AND state IN ('queued','running','suspended','resuming') LIMIT 16",
            r => (Id: r.GetString(0), State: r.GetString(1)), DateTimeOffset.UtcNow.AddSeconds(-Limits.RunAgeSeconds).ToString("O")))
        {
            writer.Exec("INSERT OR IGNORE INTO reasons VALUES($0,'workflow_timeout')", run.Id);
            CloseInteraction(run.Id, "expired");
            Change(run.Id, run.State == "queued" ? "failed" : "cancelling");
        }
        var expired = writer.Rows("SELECT run FROM interactions WHERE state='pending' AND expires<=$0 UNION SELECT run FROM block_questions WHERE state='pending' AND expires<=$0 LIMIT 16", r => r.GetString(0), Now());
        foreach (var id in expired)
        {
            CloseInteraction(id, "expired");
            Change(id, "cancelling");
        }
        var next = writer.Rows($"SELECT {Columns},prompt FROM runs WHERE state IN ('queued','running','resuming','cancelling') AND (state!='queued' OR id NOT IN (SELECT child FROM invocations WHERE armed=0)) AND (state!='cancelling' OR NOT EXISTS(SELECT 1 FROM invocations i JOIN runs c ON c.id=i.child WHERE i.parent=runs.id AND c.state IN ('running','resuming','queued','cancelling','suspended'))) AND id NOT IN (SELECT run FROM dispatching) ORDER BY created LIMIT 1",
            r => (Run: ReadRun(r), Prompt: r.GetString(r.GetOrdinal("prompt")))).SingleOrDefault();
        if (next.Run == null) return null;
        if (next.Run.State == "queued" || next.Run.State == "resuming" && (Catalog.DesignFor(next.Run.WorkflowVersion) != null || writer.Scalar("SELECT 1 FROM invocations WHERE parent=$0 AND consumed=0", next.Run.RunId) != null))
        {
            Change(next.Run.RunId, "running");
            next.Run = next.Run with { State = "running" };
        }
        writer.Exec("INSERT INTO dispatching VALUES($0)", next.Run.RunId);
        return next;
    });

    public Task WaitForWork(CancellationToken token) => wake.WaitAsync(TimeSpan.FromSeconds(1), token);
    private void Wake()
    {
        if (wake.CurrentCount < 8) wake.Release();
    }

    public void Release(string run)
    {
        lock (writer.Sync) writer.Exec("DELETE FROM dispatching WHERE run=$0", run);
    }

    public string Response(string run)
    {
        lock (writer.Sync) return writer.Scalar("SELECT response FROM interactions WHERE run=$0 AND state='resolved'", run) as string
            ?? throw new InvalidOperationException("Missing durable response");
    }

    public string? GateActivity(Run run)
    {
        lock (writer.Sync) return writer.Scalar("SELECT activity FROM run_gates WHERE run=$0", run.RunId) as string ?? Catalog.Gate(run.Workflow);
    }

    public string GateKind(Run run)
    {
        lock (writer.Sync) return writer.Scalar("SELECT kind FROM run_gates WHERE run=$0", run.RunId) as string ?? run.Workflow;
    }

    public List<Run> Suspended()
    {
        lock (writer.Sync) return writer.Rows($"SELECT {Columns} FROM runs WHERE state='suspended'", ReadRun);
    }

    public void Observe(Run run, string state, string? result = null) => writer.Write(() =>
    {
        if ((string?)writer.Scalar("SELECT state FROM runs WHERE id=$0", run.RunId) != run.State) return 0;
        if (state == "completed" && !ValidOutput(run.RunId, result))
        {
            state = "failed"; result = null;
            writer.Exec("INSERT OR REPLACE INTO reasons VALUES($0,'call_output_invalid')", run.RunId);
        }
        if (state == "completed" && RemainingAge(run) <= TimeSpan.Zero)
        {
            state = Ambiguous(run.RunId) ? "uncertain" : "failed";
            result = null;
            writer.Exec("INSERT OR IGNORE INTO reasons VALUES($0,'workflow_timeout')", run.RunId);
        }
        if (state == "completed" && run.SessionId != null)
        {
            writer.Exec("INSERT OR REPLACE INTO session_variables(session,name,value) SELECT $0,name,value FROM block_values WHERE run=$1 AND name GLOB 'vars.session.*'", run.SessionId, run.RunId);
            writer.Exec("""
                UPDATE sessions SET revision=revision+1,binding=COALESCE((SELECT binding FROM session_updates WHERE run=$1),binding),
                checkpoint=COALESCE((SELECT checkpoint FROM session_updates WHERE run=$1),checkpoint) WHERE id=$0
                """, run.SessionId, run.RunId);
        }
        if (state != "suspended") writer.Exec("DELETE FROM session_updates WHERE run=$0", run.RunId);
        Change(run.RunId, state, result == null ? null : Catalog.Secrets.Redact(result));
        if (state is "uncertain" or "failed" or "interrupted") CloseInteraction(run.RunId, "invalidated");
        if (state == "suspended" && run.Workflow == "wait-event")
        {
            if (writer.Scalar("SELECT event FROM inbox WHERE run=$0", run.RunId) != null) Change(run.RunId, "resuming");
        }
        else if (state == "suspended" && run.Workflow != "delegate")
        {
            var interactionId = Guid.NewGuid().ToString("N");
            writer.Exec("INSERT INTO interactions(id,run,revision,state,expires) VALUES($0,$1,1,'pending',$2)",
                interactionId, run.RunId, DateTimeOffset.UtcNow.AddHours(1).ToString("O"));
            journal.Append(run.RunId, "interaction.requested", new { interactionId, kind = GateKind(run) });
        }
        return 0;
    });

    private void CloseInteraction(string run, string state)
    {
        writer.Exec("UPDATE block_questions SET state=$1 WHERE run=$0 AND state IN ('staged','pending')", run, state);
        if (writer.Exec("UPDATE interactions SET state=$1,revision=revision+1 WHERE run=$0 AND state='pending'", run, state) > 0)
            journal.Append(run, "interaction." + state);
    }

    private void Change(string id, string state, string? result = null)
    {
        writer.Exec("UPDATE runs SET state=$1,result=$2 WHERE id=$0", id, state, result);
        if (state is "cancelling" or "cancelled" or "uncertain" or "failed" or "interrupted")
        {
            foreach (var child in writer.Rows("SELECT child,state FROM invocations JOIN runs ON child=id WHERE parent=$0 AND state IN ('running','queued','resuming','suspended')",
                r => (Id: r.GetString(0), State: r.GetString(1)), id))
            {
                CloseInteraction(child.Id, "cancelled");
                Change(child.Id, child.State == "queued" ? "cancelled" : "cancelling");
                writer.AfterCommit(() => Active.Signal(child.Id));
            }
        }
        if (state is "completed" or "failed" or "uncertain" or "cancelled" or "interrupted" &&
            writer.Scalar("SELECT parent FROM invocations WHERE child=$0", id) is string parent)
        {
            journal.Append(parent, "invocation.settled", new { child = id, state });
            if (writer.Scalar("SELECT 1 FROM invocations WHERE child=$0 AND tool=1", id) != null)
                journal.Append(parent, state == "completed" ? "tool.completed" : "tool.failed", new { child = id, state });
            var parentState = writer.Scalar("SELECT state FROM runs WHERE id=$0", parent) as string;
            if (state is ("uncertain" or "interrupted") && parentState is ("failed" or "cancelled"))
                Change(parent, "uncertain");
            else if (parentState == "suspended")
                Change(parent, "resuming");
        }
        if (state is "resuming" or "cancelling" or "suspended") writer.AfterCommit(Wake);
        Observability.Transitions.Add(1, new KeyValuePair<string, object?>("state", state));
        journal.Append(id, "execution." + (state == "running" ? "started" : state));
    }

    private static Run ReadRun(SqliteDataReader r)
    {
        var run = new Run(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6)) { Outcome = r.IsDBNull(8) ? null : r.GetString(8) };
        return run.Result != null && !r.IsDBNull(7)
            ? run with { TypedResult = JsonSerializer.Deserialize<JsonElement>(run.Result) } : run;
    }

    private static Decision ReadDecision(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7), r.GetString(8));
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");

    public void Dispose()
    {
        db.Dispose();
        wake.Dispose();
    }
}
