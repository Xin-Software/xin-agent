using Xin.Agent.Core;
using System.Text.Json;

namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore : IWorkflowInvocations
{
    private const string Terminal = "'completed','failed','cancelled','interrupted','uncertain'";

    private void InitializeInvocations() =>
        writer.Exec(
            """
            CREATE TABLE IF NOT EXISTS invocations(
                child TEXT PRIMARY KEY REFERENCES runs(id), parent TEXT NOT NULL REFERENCES runs(id),
                root TEXT NOT NULL REFERENCES runs(id),depth INTEGER NOT NULL,visit TEXT NOT NULL,
                trace_span TEXT,tool INTEGER NOT NULL,bookmark TEXT NOT NULL,call_key TEXT NOT NULL,binding TEXT NOT NULL,contract TEXT NOT NULL,armed INTEGER NOT NULL DEFAULT 0,consumed INTEGER NOT NULL DEFAULT 0,model_attempt TEXT REFERENCES attempts(id),
                UNIQUE(parent,visit,call_key));
            CREATE INDEX IF NOT EXISTS invocation_root ON invocations(root);
            CREATE TEMP VIEW run_tree AS WITH RECURSIVE tree(ancestor,child) AS (
                SELECT id,id FROM runs UNION ALL SELECT ancestor,i.child FROM tree JOIN invocations i ON i.parent=tree.child
            ) SELECT ancestor,child FROM tree;
            """
        );

    public InvocationOrigin TraceParent(string run)
    {
        lock (writer.Sync)
            return writer
                    .Rows(
                        "SELECT root,parent,visit,depth,trace_span FROM invocations WHERE child=$0",
                        r => new InvocationOrigin(
                            r.GetString(0),
                            r.GetString(1),
                            r.GetString(2),
                            r.GetInt32(3),
                            r.IsDBNull(4) ? null : r.GetString(4)
                        ),
                        run
                    )
                    .SingleOrDefault()
                ?? new(run);
    }

    private bool InvocationPolicyCurrent(string run)
    {
        var bindings = writer.Rows(
            "SELECT binding,contract,owner FROM run_tree JOIN invocations ON invocations.child=ancestor JOIN runs ON runs.id=ancestor WHERE run_tree.child=$0",
            r => (Binding: r.GetString(0), Revision: r.GetString(1), Owner: r.GetString(2)),
            run
        );
        return bindings.All(b =>
            Catalog.TryCallable(b.Binding, out var target)
            && Catalog.Available(target)
            && b.Revision == target.Revision
            && Catalog.Permits(b.Owner, "workflow/" + target.Name)
        );
    }

    public bool HasCalls(string parent)
    {
        lock (writer.Sync)
            return writer.Scalar("SELECT 1 FROM invocations WHERE parent=$0", parent) != null;
    }

    public bool IsChild(string run)
    {
        lock (writer.Sync)
            return writer.Scalar("SELECT 1 FROM invocations WHERE child=$0", run) != null;
    }

    public IReadOnlyList<Invocation> BeginCalls(
        string parent,
        string visit,
        string bookmark,
        IReadOnlyList<WorkflowCall> calls,
        bool tools = false
    ) =>
        writer.Write(() =>
        {
            if (
                calls.Count < 1
                || calls.Count > Catalog.CallLimits.Batch
                || calls.Select(c => c.Key).Distinct().Count() != calls.Count
            )
                throw new InvalidDataException("invalid_call_batch");
            if (!OperationAdmitted(parent)) throw new InvalidOperationException("caller_unavailable");
            var owner =
                writer.Scalar("SELECT owner FROM runs WHERE id=$0", parent)
                    as string
                ?? throw new InvalidOperationException("caller_unavailable");
            var root =
                writer.Scalar("SELECT root FROM invocations WHERE child=$0", parent) as string
                ?? parent;
            var depth =
                Convert.ToInt32(
                    writer.Scalar("SELECT depth FROM invocations WHERE child=$0", parent)
                ) + 1;
            foreach (var call in calls)
            {
                if (
                    string.IsNullOrEmpty(call.Key)
                    || call.Key.Length > 256
                    || !Catalog.TryCallable(call.Binding, out var target)
                    || !Catalog.Available(target)
                )
                    throw new InvalidOperationException("callable_unavailable");
                DemandResource(parent, "workflow", target.Name);
                target.Input.Validate(call.Input);
                Catalog.Secrets.Reject(call.Input);
                if (
                    writer.Scalar(
                        "SELECT child FROM invocations WHERE parent=$0 AND visit=$1 AND call_key=$2",
                        parent,
                        visit,
                        call.Key
                    )
                    is string prior
                )
                {
                    if (
                        writer.Scalar(
                            "SELECT 1 FROM invocations JOIN runs ON runs.id=child WHERE child=$0 AND binding=$1 AND prompt=$2 AND contract=$3 AND bookmark=$4",
                            prior,
                            target.Binding,
                            call.Input,
                            target.Revision,
                            bookmark
                        ) == null
                    )
                        throw new InvalidDataException("invocation_conflict");
                    continue;
                }
                if (
                    depth > Catalog.CallLimits.Depth
                    || Convert.ToInt32(
                        writer.Scalar("SELECT count(*) FROM invocations WHERE root=$0", root)
                    ) >= Catalog.CallLimits.Total
                    || Convert.ToInt32(
                        writer.Scalar(
                            $"SELECT count(*) FROM invocations JOIN runs ON child=id WHERE root=$0 AND state NOT IN ({Terminal})",
                            root
                        )
                    ) >= Catalog.CallLimits.Outstanding
                    || Convert.ToInt32(
                        writer.Scalar($"SELECT count(*) FROM runs WHERE state NOT IN ({Terminal})")
                    ) >= 256
                    || Convert.ToInt32(writer.Scalar("SELECT count(*) FROM runs")) >= 10000
                )
                    throw new InvalidOperationException("invocation_limit");
                if (
                    writer.Scalar(
                        $"SELECT 1 FROM run_tree JOIN runs ON id=ancestor WHERE child=$0 AND state IN ({Terminal},'cancelling')",
                        parent
                    ) != null
                )
                    throw new InvalidOperationException("ancestor_unavailable");
                if (tools && TreeToolAdmissions(parent) >= Limits.Tools)
                    throw new InvalidOperationException("tool_limit");
                var child = InsertRun(
                    owner,
                    new(
                        target.Workflow,
                        target.Version,
                        call.Input,
                        Guid.NewGuid().ToString("N"),
                        null,
                        target.Revision
                    )
                );
                writer.Exec(
                    "INSERT INTO invocations(child,parent,root,depth,visit,call_key,binding,contract,bookmark,tool,trace_span,model_attempt) VALUES($0,$1,$2,$3,$4,$5,$6,$7,$8,$9,$10,CASE WHEN $9 THEN (SELECT id FROM attempts WHERE run=$1 AND visit=$4 ORDER BY rowid DESC LIMIT 1) END)",
                    child.RunId,
                    parent,
                    root,
                    depth,
                    visit,
                    call.Key,
                    target.Binding,
                    target.Revision,
                    bookmark,
                    tools,
                    System.Diagnostics.Activity.Current?.SpanId.ToString()
                );
                var block = Catalog.CurrentBlock.Value;
                var inherited = new[]
                {
                    Scope(parent, ""),
                    block?.Run == parent ? Scope(parent, block.Value.Block) : null,
                    Catalog.SubjectGrants(owner)?.ToArray(),
                }.OfType<string[]>();
                SaveScope(
                    child.RunId,
                    "",
                    inherited.Aggregate(target.Grants.AsEnumerable(), (a, b) => a.Intersect(b))
                );
                WriteResolution(
                    parent,
                    new("workflow", target.Name, 1, target.Revision, target.Description)
                );
                var edge = new
                {
                    root,
                    parent,
                    child = child.RunId,
                    visit,
                    call.Key,
                    target.Binding,
                    depth,
                };
                if (tools)
                    writer.Changed(parent);
                writer.Changed(parent);
                writer.Changed(child.RunId);
            }
            return ReadInvocations("parent=$0 AND visit=$1 AND bookmark=$2", parent, visit, bookmark);
        });

    private long TreeActivityCharges(string run) => Convert.ToInt64(writer.Scalar("""
        SELECT COALESCE(sum(activations),0) FROM activity_charges WHERE run IN
        (SELECT child FROM run_tree WHERE ancestor=COALESCE((SELECT root FROM invocations WHERE child=$0),$0))
        """, run));

    // Receipts are charged at admission, including failed/cancelled operations. Deterministic
    // child calls do not consume the model-tool budget. All callers hold writer's transaction.
    private long TreeToolAdmissions(string run) => Convert.ToInt64(writer.Scalar("""
        WITH tree AS (SELECT child FROM run_tree WHERE ancestor=COALESCE((SELECT root FROM invocations WHERE child=$0),$0))
        SELECT (SELECT count(*) FROM local_calls WHERE run IN tree) +
               (SELECT count(*) FROM invocations WHERE tool=1 AND parent IN tree)
        """, run));

    private const string InvocationQuery = """
        SELECT parent,root,child,visit,call_key,binding,state,result,
            EXISTS(SELECT 1 FROM reasons WHERE run=child AND reason='call_output_invalid'),
            (SELECT value FROM block_values WHERE run=child AND name='reply.outcome'),
            (SELECT value FROM block_values WHERE run=child AND name='reply.operation') FROM invocations JOIN runs ON id=child
        """;

    private List<Invocation> ReadInvocations(string where, params object?[] args) => ReadInvocationsPage(where, null, args);
    private List<Invocation> ReadInvocationsPage(string where, int? limit, params object?[] args)
    {
        lock (writer.Sync)
            return writer.Rows(
                InvocationQuery + " WHERE " + where + " ORDER BY invocations.rowid" + (limit.HasValue ? " LIMIT " + limit.Value : ""),
                r => new Invocation(
                    r.GetString(0),
                    r.GetString(1),
                    r.GetString(2),
                    r.GetString(3),
                    r.GetString(4),
                    r.GetString(5),
                    r.GetString(6),
                    r.IsDBNull(7) ? null : r.GetString(7)
                )
                { InvalidOutput = r.GetBoolean(8), Outcome = r.IsDBNull(9) ? null : r.GetString(9), Operational = r.IsDBNull(10) ? (OperationalValue<JsonElement>?)null : JsonSerializer.Deserialize<OperationalValue<JsonElement>>(r.GetString(10), WorkflowDesign.Json) },
                args
            );
    }

    public RecordPage<Invocation> ChildInvocations(string owner, string parent, string? after = null, int limit = 50)
    {
        lock (writer.Sync)
        {
            Get(owner, parent);
            if (limit is < 1 or > 100 || after?.Length > 128) throw new ApiError(422, "invalid_record_page");
            var cursor = after == null ? 0 : Convert.ToInt64(writer.Scalar("SELECT rowid FROM invocations WHERE parent=$0 AND child=$1", parent, after)
                ?? throw new ApiError(422, "invalid_record_cursor"));
            var rows = ReadInvocationsPage("parent=$0 AND invocations.rowid>$1", limit + 1, parent, cursor);
            return new(rows.Take(limit).ToArray(), rows.Count > limit ? rows[limit - 1].Child : null);
        }
    }

    public bool Waiting(string parent, string visit)
    {
        lock (writer.Sync)
            return writer.Scalar(
                    "SELECT 1 FROM invocations WHERE parent=$0 AND visit=$1 AND consumed=0",
                    parent,
                    visit
                ) != null;
    }

    public bool MatchesBookmark(string parent, string visit, string bookmark)
    {
        lock (writer.Sync)
            return !Waiting(parent, visit)
                ? writer.Scalar("SELECT 1 FROM invocations WHERE parent=$0 AND visit=$1 AND bookmark=$2", parent, visit, bookmark) == null
                : writer.Scalar(
                    "SELECT 1 FROM invocations WHERE parent=$0 AND visit=$1 AND bookmark=$2 AND consumed=0",
                    parent,
                    visit,
                    bookmark
                ) != null;
    }

    public bool Ready(string parent, string visit)
    {
        lock (writer.Sync)
            return Waiting(parent, visit)
                && writer.Scalar(
                    $"SELECT 1 FROM invocations JOIN runs ON id=child WHERE parent=$0 AND visit=$1 AND consumed=0 AND state NOT IN ({Terminal})",
                    parent,
                    visit
                ) == null;
    }

    public IReadOnlyList<Invocation> Consume(string parent, string visit) =>
        writer.Write(() =>
        {
            if (!Ready(parent, visit))
                throw new InvalidOperationException("call_not_ready");
            var receipts = ReadInvocations("parent=$0 AND visit=$1 AND consumed=0", parent, visit);
            foreach (var receipt in receipts)
            {
                if (receipt.State is ("completed" or "failed") && !InvocationPolicyCurrent(receipt.Child))
                    throw new InvalidOperationException("call_authority_changed");
                writer.Changed(parent);
            }
            writer.Exec(
                "UPDATE invocations SET consumed=1 WHERE parent=$0 AND visit=$1 AND consumed=0",
                parent,
                visit
            );
            return receipts;
        });

    private void ArmCalls(string run, IEnumerable<string> visits)
    {
        foreach (var visit in visits)
            writer.Exec(
                "UPDATE invocations SET armed=1 WHERE parent=$0 AND visit=$1 AND consumed=0",
                run,
                visit
            );
    }

    public bool HasUnsettledChildren(string parent)
    {
        lock (writer.Sync)
            return writer.Scalar($"SELECT 1 FROM run_tree JOIN runs ON id=child WHERE ancestor=$0 AND child!=$0 AND (state NOT IN ({Terminal}) OR state IN ('uncertain','interrupted'))", parent) != null;
    }

    public bool HasUnsettledChildren(string parent, string visit)
    {
        lock (writer.Sync)
            return writer.Scalar($"SELECT 1 FROM invocations origin JOIN run_tree tree ON tree.ancestor=origin.child JOIN runs ON runs.id=tree.child WHERE origin.parent=$0 AND origin.visit=$1 AND (runs.state NOT IN ({Terminal}) OR runs.state IN ('uncertain','interrupted'))", parent, visit) != null;
    }

    private bool ValidOutput(string run, string? result)
    {
        if (writer.Scalar("SELECT binding FROM invocations WHERE child=$0", run) is not string key)
            return true;
        try
        {
            if (result == null || !Catalog.TryCallable(key, out var target))
                return false;
            target.ValidateResult(writer.Scalar("SELECT value FROM block_values WHERE run=$0 AND name='reply.outcome'", run) as string, result);
            return true;
        }
        catch (Exception e) when (e is InvalidDataException or JsonException)
        {
            return false;
        }
    }
}
