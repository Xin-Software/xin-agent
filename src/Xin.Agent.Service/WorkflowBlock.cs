using System.Globalization;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;

namespace Xin.Agent.Service;

public interface IWorkflowModel
{
    Task<string> Invoke(WorkflowRow row, string prompt, ActivityExecutionContext context);
}

[Activity("Xin")]
public sealed class WorkflowBlock : Activity
{
    [Input]
    public Input<string> Settings { get; set; } = default!;

    private WorkflowRow Row(ActivityExecutionContext c) =>
        JsonSerializer.Deserialize<WorkflowRow>(Settings.Get(c)!, WorkflowDesign.Json)!;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext c)
    {
        var row = Row(c);
        var db = c.GetRequiredService<RunStore>();
        var run = c.RootRun();
        var number = db.BeginVisit(run, c.Id, row);
        db.BlockEvent(run, row.Id, c.Id, "block.started", new { row.Title, number });
        var graph = WorkflowLibrary.DesignFor(db.BlockVersion(run))!;
        var values = db.BlockValues(run);
        try
        {
            if (values.ContainsKey("blocked." + row.Id))
            {
                await c.CompleteActivityWithOutcomesAsync("blocked");
                return;
            }
            string Input(string text) => Expand(text, values, row.Id);
            if (WorkflowDesign.Human(row.Kind))
            {
                var initial = graph.Start == row.Id && !values.ContainsKey(row.Id);
                if (initial)
                {
                    await HumanAnswer(c, row, c.GetWorkflowInput<string>("prompt") ?? "");
                    return;
                }
                var options =
                    row.Kind == "Text input"
                        ? []
                        : row.Routes.Where(r => r.Id != "failed").Select(r => r.Label).ToArray();
                db.StageQuestion(run, c.Id, row.Id, row.Kind, row.Title, Input(row.Text), options);
                c.CreateBookmark(Resume);
                return;
            }
            string output;
            string[] exits;
            switch (row.Kind)
            {
                case "Agent":
                case "Inference":
                    output = await c.GetRequiredService<IWorkflowModel>()
                        .Invoke(row, Input(row.Text), c);
                    if (row.Schema?.Count > 0)
                    {
                        using var doc = JsonDocument.Parse(output);
                        foreach (var (key, type) in row.Schema)
                            if (
                                !doc.RootElement.TryGetProperty(key, out var v)
                                || type switch
                                {
                                    "number" => v.ValueKind != JsonValueKind.Number,
                                    "boolean" => v.ValueKind
                                        is not (JsonValueKind.True or JsonValueKind.False),
                                    _ => v.ValueKind != JsonValueKind.String,
                                }
                            )
                                throw new InvalidDataException("structured_result_mismatch");
                    }
                    exits = ["done"];
                    break;
                case "Set variable":
                    output = Input(row.Text);
                    if (row.Op == "add")
                        output = (
                            Number(values.GetValueOrDefault("vars." + row.Variable, "0"))
                            + Number(output)
                        ).ToString(CultureInfo.InvariantCulture);
                    db.PutBlockValue(run, "vars." + row.Variable, output);
                    exits = ["done"];
                    break;
                case "Condition":
                    var left = Input(row.Text);
                    var right = Input(row.Operand ?? "");
                    var yes = row.Op switch
                    {
                        "equals" => left == right,
                        "greater" => Number(left) > Number(right),
                        _ => Number(left) >= Number(right),
                    };
                    output = yes ? "true" : "false";
                    exits = [output];
                    break;
                case "Parallel":
                    output = "";
                    exits = WorkflowDesign.Ports(row);
                    break;
                default:
                    throw new InvalidDataException("unknown_block");
            }
            await Follow(c, row, output, exits);
        }
        catch (Exception e)
            when (e is not OperationCanceledException
                && !c.CancellationToken.IsCancellationRequested
            )
        {
            db.BlockEvent(
                run,
                row.Id,
                c.Id,
                "block.failed",
                new { row.Title, reason = e.GetType().Name }
            );
            if (row.Routes.Any(r => r.Id == "failed") && !db.Ambiguous(run))
                await Follow(c, row, "", ["failed"]);
            else
            {
                db.PutBlockValue(run, "failed." + row.Id, "true");
                MarkBlocked(graph, db, run, row.Id, c.Id);
                await c.CompleteActivityWithOutcomesAsync("unhandled");
            }
        }
    }

    private static void MarkBlocked(WorkflowDesign graph, RunStore db, string run, string failed, string visit)
    {
        HashSet<string> unavailable = [failed];
        bool changed;
        do
        {
            changed = false;
            foreach (var row in graph.Rows.Where(r => !unavailable.Contains(r.Id) && r.Id != graph.Start))
            {
                var incoming = graph.Rows.Where(r => r.Routes.Any(e => e.To == row.Id)).ToList();
                var requiresMissing = new[] { row.Text, row.Operand ?? "" }.SelectMany(text => WorkflowDesign.Binding.Matches(text).Select(m => m.Groups[1].Value)).Any(unavailable.Contains);
                if (!requiresMissing && !incoming.All(r => unavailable.Contains(r.Id))) continue;
                unavailable.Add(row.Id); changed = true;
                db.PutBlockValue(run, "blocked." + row.Id, failed);
                db.BlockEvent(run, row.Id, visit, "block.blocked", new { row.Title, source = failed });
            }
        } while (changed);
    }

    private static decimal Number(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

    private async ValueTask Resume(ActivityExecutionContext c)
    {
        var row = Row(c);
        await HumanAnswer(c, row, c.GetRequiredService<RunStore>().QuestionAnswer(c.Id));
    }

    private static async ValueTask HumanAnswer(
        ActivityExecutionContext c,
        WorkflowRow row,
        string answer
    )
    {
        var exit =
            row.Kind == "Text input"
                ? "done"
                : row.Routes.FirstOrDefault(r => r.Label == answer && r.Id != "failed")?.Id
                    ?? throw new InvalidDataException("invalid_choice");
        await Follow(c, row, answer, [exit]);
    }

    private static async ValueTask Follow(
        ActivityExecutionContext c,
        WorkflowRow row,
        string output,
        string[] exits
    )
    {
        var db = c.GetRequiredService<RunStore>();
        var run = c.RootRun();
        db.VisitOutput(c.Id, output);
        db.PutBlockValue(run, row.Id, output);
        var values = db.BlockValues(run);
        // Connections live on the native Elsa flowchart. The row projection has their target IDs.
        var graph = WorkflowLibrary.DesignFor(db.BlockVersion(run))!;
        foreach (
            var route in graph
                .Rows.Single(r => r.Id == row.Id)
                .Routes.Where(r => exits.Contains(r.Id))
        )
        {
            var value = route.Value == null ? output : Expand(route.Value, values, row.Id);
            if (route.To == "$finish")
            {
                if (route.Value != "")
                {
                    db.SetReply(run, c.Id, value);
                    c.WorkflowExecutionContext.Output["result"] = value;
                }
            }
            else
                db.PutBlockValue(run, "input." + route.To, value);
            db.BlockEvent(
                run,
                row.Id,
                c.Id,
                "block.routed",
                new
                {
                    row.Title,
                    exit = route.Id,
                    route.Label,
                    destination = route.To,
                }
            );
        }
        await c.CompleteActivityWithOutcomesAsync(exits);
    }

    private static string Expand(string text, Dictionary<string, string> values, string block)
    {
        var result = WorkflowDesign.Binding.Replace(
            text,
            m =>
            {
                var id = m.Groups[1].Value;
                var field = m.Groups[2].Value;
                var key = id switch
                {
                    "vars" => "vars." + field,
                    "input" => "input." + block,
                    _ => id,
                };
                if (!values.TryGetValue(key, out var v))
                    throw new InvalidDataException("missing_input_" + key);
                if (id is "vars" or "input" || field is "" or "result" or "answer")
                    return v;
                using var data = JsonDocument.Parse(v);
                var element = data.RootElement;
                foreach (var part in field.Split('.'))
                    element = element.GetProperty(part);
                return element.ToString();
            }
        );
        if (result.Length > 8192)
            throw new InvalidDataException("block_input_limit");
        return result;
    }
}

public sealed partial class RunStore
{
    internal string BlockVersion(string run)
    {
        lock (sync)
            return (string)Scalar("SELECT version FROM runs WHERE id=$0", run)!;
    }

    internal void SetReply(string run, string visit, string output) =>
        Write(() =>
        {
            if (
                Exec("INSERT OR IGNORE INTO block_values VALUES($0,'reply.visit',$1)", run, visit)
                    == 0
                && Scalar("SELECT value FROM block_values WHERE run=$0 AND name='reply.visit'", run)
                    as string
                    != visit
            )
                throw new InvalidDataException("competing_replies");
            return 0;
        });

    internal void PutBlockValue(string run, string key, string value) =>
        Write(() =>
            Exec(
                "INSERT OR REPLACE INTO block_values VALUES($0,$1,$2)",
                run,
                key,
                ProtectedValues.Redact(value)
            )
        );

    internal Dictionary<string, string> BlockValues(string run)
    {
        lock (sync)
            return Rows(
                    "SELECT name,value FROM block_values WHERE run=$0",
                    r => (r.GetString(0), r.GetString(1)),
                    run
                )
                .ToDictionary();
    }

    internal void BlockEvent(string run, string block, string visit, string type, object data) =>
        Write(() =>
        {
            Exec(
                "INSERT INTO journal(run,seq,occurred,type,activity,occurrence) SELECT $0,COALESCE(MAX(seq),0)+1,$1,$2,$3,$4 FROM journal WHERE run=$0",
                run,
                Now(),
                type,
                block,
                visit
            );
            Payload(run, data);
            return 0;
        });

    internal void StageQuestion(
        string run,
        string visit,
        string block,
        string kind,
        string title,
        string description,
        string[] choices
    ) =>
        Write(() =>
            Exec(
                "INSERT OR IGNORE INTO block_questions VALUES($0,$1,$2,$3,$4,$5,$6,'staged',NULL,NULL,NULL,$7,$8)",
                visit,
                run,
                block,
                kind == "Text input" ? "text"
                    : kind == "Confirmation" ? "confirm"
                    : "choice",
                title,
                description,
                JsonSerializer.Serialize(choices),
                Now(),
                DateTimeOffset.UtcNow.AddHours(1).ToString("O")
            )
        );

    internal string QuestionAnswer(string visit)
    {
        lock (sync)
            return Scalar(
                    "SELECT answer FROM block_questions WHERE id=$0 AND state='resolved'",
                    visit
                ) as string
                ?? throw new InvalidDataException("pending_answer");
    }

    internal string? ResolvedVisit(string run, IEnumerable<string> visits)
    {
        lock (sync)
            return visits.FirstOrDefault(v =>
                Scalar(
                    "SELECT id FROM block_questions WHERE id=$0 AND run=$1 AND state='resolved'",
                    v,
                    run
                ) != null
            );
    }

    internal bool HaveQuestions(string run, IEnumerable<string> visits)
    {
        lock (sync)
            return visits.All(v =>
                Scalar("SELECT id FROM block_questions WHERE run=$0 AND id=$1", run, v) != null
            );
    }

    internal void WaitQuestions(Run run, IEnumerable<string> visits) =>
        Write(() =>
        {
            if (IsCancelling(run.RunId))
                return 0;
            foreach (var v in visits)
                if (
                    Exec(
                        "UPDATE block_questions SET state='pending' WHERE id=$0 AND run=$1 AND state='staged'",
                        v,
                        run.RunId
                    ) > 0
                )
                    Append(run.RunId, "interaction.requested", new { interactionId = v });
            Change(run.RunId, ResolvedVisit(run.RunId, visits) == null ? "suspended" : "resuming");
            return 0;
        });

    private List<Decision> Questions(string? owner, string? id, string? run) =>
        Rows(
            """
            SELECT q.id,q.run,q.kind,q.title,q.description,q.options,q.state,q.answer,q.created,q.expires FROM block_questions q
            JOIN runs r ON r.id=q.run WHERE q.state!='staged' AND ($0 IS NULL OR r.owner=$0) AND ($1 IS NULL OR q.id=$1)
            AND ($2 IS NULL OR q.run=$2) ORDER BY (q.state='pending') DESC,q.rowid LIMIT 256
            """,
            r => new Decision(
                r.GetString(0),
                r.GetString(1),
                r.GetString(6) == "pending" ? 1 : 2,
                r.GetString(6),
                r.IsDBNull(7) ? null : r.GetString(7),
                r.GetString(9),
                r.GetString(2),
                r.GetString(4),
                r.GetString(8)
            )
            {
                Question = r.GetString(3),
                Choices = JsonSerializer.Deserialize<string[]>(r.GetString(5)),
            },
            owner,
            id,
            run
        );
}
