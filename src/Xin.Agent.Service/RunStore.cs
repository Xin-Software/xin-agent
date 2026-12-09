using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Xin.Agent.Service;

public sealed partial class RunStore : IDisposable
{
    private readonly SqliteConnection db;
    private readonly object sync = new();
    private readonly SemaphoreSlim wake = new(0, 8);
    private const string Columns = "id,workflow,version,state,created,result,session";
    private const string DecisionColumns = "i.id,i.run,i.revision,i.state,i.response,i.expires,COALESCE((SELECT kind FROM run_gates WHERE run=i.run),r.workflow),substr(r.prompt,1,512),r.created";

    public ExecutionLimits Limits { get; }

    public RunStore(string path, ExecutionLimits? limits = null, int databaseMiB = 512)
    {
        Limits = limits ?? new ExecutionLimits();
        db = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        if (databaseMiB is < 1 or > 16384) throw new InvalidDataException("Application database limit must be 1 to 16384 MiB");
        db.Open();
        var pages = databaseMiB * 1048576L / Convert.ToInt64(Scalar("PRAGMA page_size"));
        if (Convert.ToInt64(Scalar($"PRAGMA max_page_count={pages}")) > pages)
            throw new InvalidDataException("Application database already exceeds configured limit");
        Exec("PRAGMA journal_mode=WAL");
        Exec("PRAGMA foreign_keys=ON");
        if (Convert.ToInt32(Scalar("PRAGMA user_version")) > 3)
            throw new InvalidOperationException("Unsupported application database version");
        var schema = Convert.ToInt32(Scalar("PRAGMA user_version"));
        if (schema == 0) Write(() => Exec("""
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
        if (schema < 2) Write(() => Exec("""
            ALTER TABLE runs ADD COLUMN session TEXT REFERENCES sessions(id);
            CREATE TABLE sessions(id TEXT PRIMARY KEY,owner TEXT NOT NULL,workflow TEXT NOT NULL,revision INTEGER NOT NULL DEFAULT 0,
                binding TEXT,checkpoint TEXT);
            CREATE TABLE session_updates(run TEXT PRIMARY KEY REFERENCES runs(id),binding TEXT NOT NULL,checkpoint TEXT NOT NULL);
            CREATE TABLE preferences(owner TEXT PRIMARY KEY,workflow TEXT);
            PRAGMA user_version=2;
            """));
        if (schema < 3) Write(() => Exec("""
            ALTER TABLE journal ADD COLUMN activity TEXT;
            ALTER TABLE journal ADD COLUMN occurrence TEXT;
            PRAGMA user_version=3;
            """));
        Exec("CREATE TABLE IF NOT EXISTS resolutions(run TEXT NOT NULL REFERENCES runs(id),type TEXT NOT NULL,id TEXT NOT NULL,revision TEXT NOT NULL)");
        Exec("CREATE TABLE IF NOT EXISTS proposed_calls(run TEXT PRIMARY KEY REFERENCES runs(id),call TEXT NOT NULL,result TEXT)");
        Exec("CREATE TABLE IF NOT EXISTS inbox(event TEXT PRIMARY KEY,run TEXT UNIQUE REFERENCES runs(id),value TEXT NOT NULL,digest TEXT NOT NULL)");
        Exec("CREATE TABLE IF NOT EXISTS external(run TEXT PRIMARY KEY REFERENCES runs(id),key TEXT UNIQUE NOT NULL,revision TEXT NOT NULL,remote TEXT,value TEXT,polls INTEGER NOT NULL,due TEXT NOT NULL)");
        Exec("CREATE TABLE IF NOT EXISTS callbacks(event TEXT PRIMARY KEY,run TEXT NOT NULL REFERENCES runs(id),digest TEXT NOT NULL)");
        Exec("CREATE TABLE IF NOT EXISTS local_intents(run TEXT PRIMARY KEY REFERENCES runs(id),done INTEGER NOT NULL)");
        Exec("CREATE TABLE IF NOT EXISTS live_grants(run TEXT PRIMARY KEY REFERENCES runs(id), interaction TEXT UNIQUE NOT NULL,digest TEXT NOT NULL,consumed INTEGER NOT NULL)");
        Exec("CREATE TABLE IF NOT EXISTS admissions(run TEXT PRIMARY KEY REFERENCES runs(id),fingerprint TEXT NOT NULL)");
        Exec("CREATE TABLE IF NOT EXISTS external_failures(run TEXT PRIMARY KEY REFERENCES runs(id))");
        Exec("CREATE TABLE IF NOT EXISTS annotations(run TEXT REFERENCES runs(id),seq INTEGER,actor TEXT NOT NULL,note TEXT NOT NULL,PRIMARY KEY(run,seq))");
        Exec("CREATE TABLE IF NOT EXISTS children(child TEXT PRIMARY KEY,run TEXT NOT NULL REFERENCES runs(id),occurrence TEXT NOT NULL,version TEXT NOT NULL,UNIQUE(run,occurrence))");
        Exec("CREATE TABLE IF NOT EXISTS policies(run TEXT PRIMARY KEY REFERENCES runs(id), revision TEXT NOT NULL)");
        Exec("CREATE TEMP TABLE dispatching(run TEXT PRIMARY KEY)");
        Exec("CREATE TABLE IF NOT EXISTS reasons(run TEXT PRIMARY KEY REFERENCES runs(id),reason TEXT NOT NULL)");
        Exec("CREATE TABLE IF NOT EXISTS remote_checkpoints(run TEXT PRIMARY KEY REFERENCES runs(id),checkpoint TEXT)");
        Exec("CREATE TABLE IF NOT EXISTS local_calls(id TEXT PRIMARY KEY,run TEXT REFERENCES runs(id),intent INTEGER NOT NULL,done INTEGER NOT NULL)");
        Exec("CREATE TABLE IF NOT EXISTS payloads(run TEXT NOT NULL,seq INTEGER NOT NULL,data TEXT NOT NULL,PRIMARY KEY(run,seq),FOREIGN KEY(run,seq) REFERENCES journal(run,seq))");
        Exec("CREATE TABLE IF NOT EXISTS metrics(run TEXT REFERENCES runs(id),name TEXT NOT NULL,value REAL NOT NULL,seq INTEGER NOT NULL,PRIMARY KEY(run,seq))");
        Exec("CREATE TABLE IF NOT EXISTS external_decisions(run TEXT REFERENCES runs(id),key TEXT NOT NULL,checkpoint TEXT NOT NULL,digest TEXT NOT NULL,operation TEXT NOT NULL,outcome TEXT NOT NULL,PRIMARY KEY(run,key),UNIQUE(run,checkpoint))");
        Exec("CREATE TABLE IF NOT EXISTS run_gates(run TEXT PRIMARY KEY REFERENCES runs(id),activity TEXT NOT NULL,kind TEXT NOT NULL)");
        Exec("CREATE TABLE IF NOT EXISTS remote_cancellations(run TEXT PRIMARY KEY REFERENCES runs(id))");
        Exec("CREATE TABLE IF NOT EXISTS session_models(session TEXT PRIMARY KEY REFERENCES sessions(id),profile TEXT NOT NULL)");
        InitializeWorkflows();
        InitializeUsage();
    }

    public void SetReason(string run, string reason) => Write(() => Exec("INSERT OR IGNORE INTO reasons VALUES($0,$1)", run, reason));

    public bool PolicyCurrent(Run run)
    {
        lock (sync) return (Catalog.Builtins.GetValueOrDefault(run.Workflow) == run.WorkflowVersion || WorkflowLibrary.Known(run.WorkflowVersion)) &&
            Scalar("SELECT revision FROM policies WHERE run=$0", run.RunId) as string == Catalog.PolicyRevision;
    }

    public Run? Prior(string owner, string key, string fingerprint)
    {
        lock (sync)
        {
            var prior = Rows("SELECT runs.id,fingerprint FROM admissions JOIN runs ON admissions.run=runs.id WHERE owner=$0 AND key=$1",
                r => (Run: r.GetString(0), Fingerprint: r.GetString(1)), owner, key).SingleOrDefault();
            if (prior.Run == null) return null;
            if (prior.Fingerprint != fingerprint) throw new ApiError(409, "idempotency_conflict");
            return Get(owner, prior.Run);
        }
    }

    public Run Admit(string owner, Submission input) => Write(() =>
    {
        if (Prior(owner, input.Key, input.Fingerprint) is { } original) return original;
        var prior = Rows("SELECT id,workflow,version,prompt,session FROM runs WHERE owner=$0 AND key=$1", r =>
            (Id: r.GetString(0), Workflow: r.GetString(1), Version: r.GetString(2), Prompt: r.GetString(3), Session: r.IsDBNull(4) ? null : r.GetString(4)), owner, input.Key);
        if (prior.Count != 0)
        {
            var p = prior[0];
            if (p.Workflow != input.Workflow || p.Version != input.Version || p.Prompt != input.Prompt || p.Session != input.SessionId)
                throw new ApiError(409, "idempotency_conflict");
            return Get(owner, p.Id);
        }
        if (Convert.ToInt64(Scalar("SELECT count(*) FROM runs WHERE state IN ('queued','running','resuming','suspended','cancelling')")) >= 256)
            throw new ApiError(429, "capacity");
        if (Convert.ToInt64(Scalar("SELECT count(*) FROM runs")) >= 10000)
            throw new ApiError(429, "retained_run_capacity");
        if (input.SessionId != null && Convert.ToInt64(Scalar("SELECT count(*) FROM runs WHERE session=$0 AND state IN ('running','queued','resuming','suspended','cancelling','uncertain')", input.SessionId)) != 0)
            throw new ApiError(409, "session_busy");
        var id = Guid.NewGuid().ToString("N");
        Exec("INSERT INTO runs VALUES($0,$1,$2,$3,$4,$5,'queued',$6,NULL,$7)", id, owner, input.Key,
            input.Workflow, input.Version, input.Prompt, Now(), input.SessionId);
        if (LocalDefinitions.Gate(input.Version) is { } gate)
            Exec("INSERT INTO run_gates VALUES($0,$1,$2)", id, gate.Activity, gate.Kind);
        Exec("INSERT INTO admissions VALUES($0,$1)", id, input.Fingerprint);
        Exec("INSERT INTO policies VALUES($0,$1)", id, Catalog.PolicyRevision);
        Append(id, "execution.queued", new { input.Workflow, workflowVersion = input.Version, input.SessionId });
        Wake();
        return Get(owner, id);
    });

    public Run Get(string owner, string id)
    {
        lock (sync)
        {
            var run = Rows($"SELECT {Columns} FROM runs WHERE id=$0 AND owner=$1", ReadRun, id, owner)
                .SingleOrDefault() ?? throw new ApiError(404, "unknown_run");
            return run with { Reason = Scalar("SELECT reason FROM reasons WHERE run=$0", id) as string };
        }
    }

    public List<Run> List(string owner)
    {
        lock (sync)
            return Rows($"SELECT {Columns} FROM runs WHERE owner=$0 ORDER BY created DESC LIMIT 100", ReadRun, owner);
    }

    public List<JournalEvent> Events(string owner, string id, long after, bool replay = true, string? eventType = null, string? activity = null, TraceFilter? filter = null)
    {
        lock (sync)
        {
            var run = Get(owner, id);
            var latest = Convert.ToInt64(Scalar("SELECT COALESCE(MAX(seq),0) FROM journal WHERE run=$0", id));
            if (after > latest) throw new ApiError(422, "cursor_ahead");
            var earliest = Math.Max(1, latest - 127);
            if (replay && after < earliest - 1) throw new ReplayGap(earliest);
            if ((filter?.Workflow != null && filter.Workflow != run.Workflow) ||
                (filter?.WorkflowVersion != null && filter.WorkflowVersion != run.WorkflowVersion)) return [];
            return Rows("""
                SELECT seq,occurred,type,activity,occurrence,COALESCE(data,'{}')
                FROM journal LEFT JOIN payloads USING(run,seq)
                WHERE run=$0 AND seq>$1 AND ($2 IS NULL OR type=$2) AND ($3 IS NULL OR activity=$3)
                AND ($4 IS NULL OR occurred>=$4) AND ($5 IS NULL OR occurred<=$5)
                AND ($6 IS NULL OR (type='resource.resolved' AND json_extract(data,'$.id')=$6))
                AND ($7 IS NULL OR substr(type,instr(type,'.')+1)=$7)
                ORDER BY seq LIMIT 64
                """,
                r => new JournalEvent($"{id}/{r.GetInt64(0)}", id, r.GetInt64(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), JsonSerializer.Deserialize<JsonElement>(r.GetString(5))), id, after, eventType, activity, filter?.From, filter?.Until, filter?.ResourceId, filter?.Outcome);
        }
    }

    public Run Cancel(string owner, string id)
    {
        var result = CancelStored(owner, id);
        if (result.State == "cancelling") ActiveRuns.Signal(id);
        return result;
    }

    private Run CancelStored(string owner, string id) => Write(() =>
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
        lock (sync)
            return Rows($"SELECT {DecisionColumns} FROM interactions i JOIN runs r ON r.id=i.run WHERE ($0 IS NULL OR r.owner=$0) AND ($1 IS NULL OR i.id=$1) AND ($2 IS NULL OR i.run=$2) ORDER BY (i.state='pending') DESC,r.created DESC LIMIT 256",
                ReadDecision, owner, id, run).Concat(Questions(owner, id, run)).OrderByDescending(i => i.State == "pending").ThenBy(i => i.CreatedAt).ToList();
    }

    public Decision Respond(string? owner, string actor, string id, string response, long revision, string key) => Write(() =>
    {
        ProtectedValues.Reject(response);
        var interaction = Interactions(owner, id).SingleOrDefault() ?? throw new ApiError(404, "unknown_interaction");
        if (interaction.Question != null)
        {
            if (interaction.State == "resolved" && interaction.Response == response && revision == 1 && Scalar("SELECT key FROM block_questions WHERE id=$0 AND actor=$1", id, actor) as string == key) return interaction;
            if (interaction.State != "pending" || revision != 1 || DateTimeOffset.Parse(interaction.ExpiresAt) <= DateTimeOffset.UtcNow) throw new ApiError(409, "interaction_closed_or_stale");
            if (interaction.Options.Length != 0 && !interaction.Options.Contains(response)) throw new ApiError(422, "invalid_choice");
            Exec("UPDATE block_questions SET answer=$1,state='resolved',key=$2,actor=$3 WHERE id=$0", id, response, key, actor);
            Append(interaction.RunId, "interaction.resolved", new { interactionId = id, actor });
            if ((string?)Scalar("SELECT state FROM runs WHERE id=$0", interaction.RunId) == "suspended") Change(interaction.RunId, "resuming");
            return Questions(owner, id, null).Single();
        }
        if (interaction.State == "resolved" && interaction.Response == response && revision == interaction.Revision - 1 &&
            Scalar("SELECT key FROM interactions WHERE id=$0 AND actor=$1", id, actor) as string == key)
            return interaction;
        if (interaction.State != "pending" || revision != interaction.Revision || DateTimeOffset.Parse(interaction.ExpiresAt) <= DateTimeOffset.UtcNow)
            throw new ApiError(409, "interaction_closed_or_stale");
        if (interaction.Options.Length > 0 && !interaction.Options.Contains(response)) throw new ApiError(422, "invalid_choice");
        Exec("UPDATE interactions SET state='resolved',revision=revision+1,response=$1,key=$2,actor=$3 WHERE id=$0", id, response, key, actor);
        Append(interaction.RunId, "interaction.resolved", new { interactionId = id, actor });
        if (interaction.Kind != "live-agent") Change(interaction.RunId, interaction.Kind == "confirm" && response == "reject" ? "cancelling" : "resuming");
        return Interactions(owner, id).Single();
    });

    public (Run Run, string Prompt)? Next() => Write<(Run, string)?>(() =>
    {
        foreach (var run in Rows("SELECT id,state FROM runs WHERE created<$0 AND state IN ('queued','running','suspended','resuming') LIMIT 16",
            r => (Id: r.GetString(0), State: r.GetString(1)), DateTimeOffset.UtcNow.AddSeconds(-Limits.RunAgeSeconds).ToString("O")))
        {
            Exec("INSERT OR IGNORE INTO reasons VALUES($0,'workflow_timeout')", run.Id);
            CloseInteraction(run.Id, "expired");
            Change(run.Id, run.State == "queued" ? "failed" : "cancelling");
        }
        var expired = Rows("SELECT run FROM interactions WHERE state='pending' AND expires<=$0 UNION SELECT run FROM block_questions WHERE state='pending' AND expires<=$0 LIMIT 16", r => r.GetString(0), Now());
        foreach (var id in expired)
        {
            CloseInteraction(id, "expired");
            Change(id, "cancelling");
        }
        var next = Rows($"SELECT {Columns},prompt FROM runs WHERE state IN ('queued','running','resuming','cancelling') AND id NOT IN (SELECT run FROM dispatching) ORDER BY created LIMIT 1",
            r => (Run: ReadRun(r), Prompt: r.GetString(7))).SingleOrDefault();
        if (next.Run == null) return null;
        if (next.Run.State == "queued" || next.Run.State == "resuming" && WorkflowLibrary.DesignFor(next.Run.WorkflowVersion) != null)
        {
            Change(next.Run.RunId, "running");
            next.Run = next.Run with { State = "running" };
        }
        Exec("INSERT INTO dispatching VALUES($0)", next.Run.RunId);
        return next;
    });

    public Task WaitForWork(CancellationToken token) => wake.WaitAsync(TimeSpan.FromSeconds(1), token);
    private void Wake()
    {
        if (wake.CurrentCount < 8) wake.Release();
    }

    public void Release(string run)
    {
        lock (sync) Exec("DELETE FROM dispatching WHERE run=$0", run);
    }

    public string Response(string run)
    {
        lock (sync) return Scalar("SELECT response FROM interactions WHERE run=$0 AND state='resolved'", run) as string
            ?? throw new InvalidOperationException("Missing durable response");
    }

    public string? GateActivity(Run run)
    {
        lock (sync) return Scalar("SELECT activity FROM run_gates WHERE run=$0", run.RunId) as string ?? Catalog.Gate(run.Workflow);
    }

    public string GateKind(Run run)
    {
        lock (sync) return Scalar("SELECT kind FROM run_gates WHERE run=$0", run.RunId) as string ?? run.Workflow;
    }

    public List<Run> Suspended()
    {
        lock (sync) return Rows($"SELECT {Columns} FROM runs WHERE state='suspended'", ReadRun);
    }

    public void Observe(Run run, string state, string? result = null) => Write(() =>
    {
        if ((string?)Scalar("SELECT state FROM runs WHERE id=$0", run.RunId) != run.State) return 0;
        if (state == "completed" && RemainingAge(run) <= TimeSpan.Zero)
        {
            state = Ambiguous(run.RunId) ? "uncertain" : "failed";
            result = null;
            Exec("INSERT OR IGNORE INTO reasons VALUES($0,'workflow_timeout')", run.RunId);
        }
        if (state == "completed" && run.SessionId != null)
            Exec("""
                UPDATE sessions SET revision=revision+1,binding=COALESCE((SELECT binding FROM session_updates WHERE run=$1),binding),
                checkpoint=COALESCE((SELECT checkpoint FROM session_updates WHERE run=$1),checkpoint) WHERE id=$0
                """, run.SessionId, run.RunId);
        if (state != "suspended") Exec("DELETE FROM session_updates WHERE run=$0", run.RunId);
        Change(run.RunId, state, result == null ? null : ProtectedValues.Redact(result));
        if (state is "uncertain" or "failed" or "interrupted") CloseInteraction(run.RunId, "invalidated");
        if (state == "suspended" && run.Workflow == "wait-event")
        {
            if (Scalar("SELECT event FROM inbox WHERE run=$0", run.RunId) != null) Change(run.RunId, "resuming");
        }
        else if (state == "suspended" && run.Workflow != "delegate")
        {
            var interactionId = Guid.NewGuid().ToString("N");
            Exec("INSERT INTO interactions(id,run,revision,state,expires) VALUES($0,$1,1,'pending',$2)",
                interactionId, run.RunId, DateTimeOffset.UtcNow.AddHours(1).ToString("O"));
            Append(run.RunId, "interaction.requested", new { interactionId, kind = GateKind(run) });
        }
        return 0;
    });

    private void CloseInteraction(string run, string state)
    {
        Exec("UPDATE block_questions SET state=$1 WHERE run=$0 AND state IN ('staged','pending')", run, state);
        if (Exec("UPDATE interactions SET state=$1,revision=revision+1 WHERE run=$0 AND state='pending'", run, state) > 0)
            Append(run, "interaction." + state);
    }

    private void Change(string id, string state, string? result = null)
    {
        Exec("UPDATE runs SET state=$1,result=$2 WHERE id=$0", id, state, result);
        if (state is "resuming" or "cancelling" or "suspended") Wake();
        Observability.Transitions.Add(1, new KeyValuePair<string, object?>("state", state));
        Append(id, "execution." + (state == "running" ? "started" : state));
    }

    private void Append(string id, string type, object? payload = null)
    {
        var block = Observability.CurrentBlock.Value;
        Exec("INSERT INTO journal(run,seq,occurred,type,activity,occurrence) SELECT $0,COALESCE(MAX(seq),0)+1,$1,$2,$3,$4 FROM journal WHERE run=$0",
            id, Now(), type, block?.Run == id ? block?.Block : null, block?.Run == id ? block?.Visit : null);
        if (payload != null) Payload(id, payload);
    }

    private void Payload(string run, object data) =>
        Exec("INSERT INTO payloads SELECT $0,MAX(seq),$1 FROM journal WHERE run=$0", run, JsonSerializer.Serialize(data, JsonSerializerOptions.Web));

    private static Run ReadRun(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6));
    private static Decision ReadDecision(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7), r.GetString(8));
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");

    private T Write<T>(Func<T> operation)
    {
        lock (sync)
        {
            using var transaction = db.BeginTransaction();
            current = transaction;
            try
            {
                var value = operation();
                transaction.Commit();
                return value;
            }
            finally { current = null; }
        }
    }

    private SqliteTransaction? current;
    private SqliteCommand Command(string sql, object?[] args)
    {
        var command = db.CreateCommand();
        command.Transaction = current;
        command.CommandText = sql;
        for (var i = 0; i < args.Length; ++i) command.Parameters.AddWithValue("$" + i, args[i] ?? DBNull.Value);
        return command;
    }

    private List<T> Rows<T>(string sql, Func<SqliteDataReader, T> read, params object?[] args)
    {
        using var command = Command(sql, args);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(read(reader));
        return rows;
    }

    private int Exec(string sql, params object?[] args)
    {
        using var command = Command(sql, args);
        return command.ExecuteNonQuery();
    }

    private object? Scalar(string sql, params object?[] args)
    {
        using var command = Command(sql, args);
        return command.ExecuteScalar();
    }

    public void Dispose()
    {
        db.Dispose();
        wake.Dispose();
    }
}
