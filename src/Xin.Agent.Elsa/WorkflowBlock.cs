using Xin.Agent.Core;
using System.Globalization;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;

namespace Xin.Agent.Workflows;

public interface IWorkflowModel
{
    Task<string> Invoke(WorkflowRow row, string prompt, ActivityExecutionContext context);
}

[Activity("Xin")]
public class WorkflowBlock : Activity
{
    [Input]
    public Input<string> Settings { get; set; } = default!;

    protected WorkflowRow Row(ActivityExecutionContext c) =>
        JsonSerializer.Deserialize<WorkflowRow>(Settings.Get(c)!, WorkflowDesign.Json)!;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext c)
    {
        var row = Row(c);
        var db = c.GetRequiredService<IBlockState>();
        var run = c.ExecutionRunId();
        var number = db.BeginVisit(run, c.Id, row);
        db.BlockEvent(run, row.Id, c.Id, "block.started", new { row.Title, number });
        var graph = c.GetRequiredService<Catalog>().DesignFor(db.BlockVersion(run))!;
        var values = db.BlockValues(run);
        try
        {
            if (values.ContainsKey("blocked." + row.Id))
            {
                await c.CompleteActivityWithOutcomesAsync("blocked");
                return;
            }
            var typed = graph.Data == null ? null : new TypedWorkflow(graph, c.GetRequiredService<Catalog>());
            var expanded = new Dictionary<string, string>(StringComparer.Ordinal);
            string Input(string text)
            {
                if (expanded.TryGetValue(text, out var previous)) return previous;
                string value;
                string? evidence = null;
                if (typed == null) value = ResolveInput(c, text, values, row.Id);
                else if (row.Value == null) value = text;
                else
                {
                    var input = typed.Resolve(row.Value, values);
                    typed.Input(row)?.Validate(input, row.Id + ".input");
                    evidence = input.GetRawText();
                    var plain = row.Kind is "Agent" or "Inference" || row.Kind == "Call workflow" &&
                        c.GetRequiredService<Catalog>().TryCallable(row.Tools![0], out var callable) && callable.Input.Type == "string";
                    value = plain ? input.GetString()! : input.GetRawText();
                    if (value.Length > 8192) throw new InvalidDataException("Activity input exceeds size limit.");
                }
                if (text == row.Text) db.VisitInput(c.Id, "input", evidence ?? (typed == null ? value : JsonSerializer.Serialize(value)));
                if (row.Kind == "Condition" && text == (row.Operand ?? "")) db.VisitInput(c.Id, "operand", value);
                expanded[text] = value;
                return value;
            }
            var descriptor = c.GetRequiredService<Catalog>().Activities[row.Kind];
            if (!c.GetRequiredService<Catalog>().Grants(descriptor)) throw new InvalidOperationException("activity_grant_denied");
            if (descriptor.GrantType != null)
                c.GetRequiredService<IResourceUse>().RecordResource(run, c.GetRequiredService<Catalog>().Resources.Single(r => r.Type == descriptor.GrantType && r.Id == descriptor.GrantId));
            if ((row.Tools is { Length: > 0 } || descriptor.Configuration?.Any(f => f.ResourceType == "tool") == true) && await Defer(c, row, Input(row.Text))) return;
            if (typed != null && row.Kind == "Set variable")
            {
                var operand = typed.Resolve(row.Value!, values);
                db.VisitInput(c.Id, "input", operand.GetRawText());
                var assigned = db.AssignTypedVariable(run, c.Id, typed.Variable(row), operand, row.Op == "add");
                await Follow(c, row, assigned, ["done"]);
                return;
            }
            if (typed != null && row.Kind == "Condition")
            {
                var left = typed.Resolve(row.Value!, values);
                var right = typed.Resolve(row.Right!, values);
                typed.SourceSchema(row.Value!.Source!).Validate(right, row.Id + ".right");
                db.VisitInput(c.Id, "input", left.GetRawText());
                db.VisitInput(c.Id, "operand", right.GetRawText());
                bool matches = row.Op switch
                {
                    "greater" => left.GetDecimal() > right.GetDecimal(),
                    "atLeast" => left.GetDecimal() >= right.GetDecimal(),
                    "equals" => JsonElement.DeepEquals(left, right),
                    _ => throw new InvalidDataException("Unsupported comparison.")
                };
                var outcome = matches ? "true" : "false";
                await Follow(c, row, outcome, [outcome]);
                return;
            }
            if (typed != null && this is ITypedModuleActivity native)
            {
                var input = typed.Resolve(row.Value!, values);
                typed.Input(row)!.Validate(input, row.Id + ".input");
                db.VisitInput(c.Id, "input", input.GetRawText());
                var (value, outcome) = await native.InvokeValue(c, input);
                if (!descriptor.Exits.Contains(outcome)) throw new InvalidDataException("Invalid activity outcome.");
                await Follow(c, row, value.GetRawText(), [outcome]);
                return;
            }
            if (this is ModuleActivity module)
            {
                var result = await module.InvokeAsync(c, Input(row.Text));
                if (!descriptor.Exits.Contains(result.Outcome) || result.Output.Length > 8192)
                    throw new InvalidDataException("invalid_activity_result");
                await Follow(c, row, result.Output, [result.Outcome]);
                return;
            }
            if (WorkflowDesign.Human(row.Kind))
            {
                var initial = graph.Start == row.Id && !values.ContainsKey(row.Id);
                if (initial && !(row.Kind == "Confirmation" && c.GetRequiredService<IWorkflowInvocations>().IsChild(run)))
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
            var (output, exits) = await EvaluateAsync(c, row, values, Input);
            await Follow(c, row, output, exits);
        }
        catch (Exception e)
            when (e is not OperationCanceledException
                && !c.CancellationToken.IsCancellationRequested
            )
        {
            await Fail(c, row, graph.Data != null && e.Data.Contains("xin.value") ? e.Message : e.GetType().Name);
        }
    }

    protected virtual string ResolveInput(ActivityExecutionContext context, string text, Dictionary<string, string> values, string block) => Expand(text, values, block);

    protected virtual ValueTask<bool> Defer(ActivityExecutionContext context, WorkflowRow row, string input) =>
        ValueTask.FromResult(false);

    protected static async ValueTask Fail(ActivityExecutionContext c, WorkflowRow row, string reason)
    {
        var run = c.ExecutionRunId();
        var db = c.GetRequiredService<IBlockState>();
        var graph = c.GetRequiredService<Catalog>().DesignFor(db.BlockVersion(run))!;
        db.BlockEvent(
            run,
            row.Id,
            c.Id,
            "block.failed",
            new { row.Title, reason }
        );
        if (row.Routes.Any(r => r.Id == "failed") && !c.GetRequiredService<IRunDispatch>().Ambiguous(run))
            await Follow(c, row, "", ["failed"]);
        else
        {
            db.PutBlockValue(run, "failed." + row.Id, "true");
            MarkBlocked(graph, db, run, row.Id, c.Id);
            await c.CompleteActivityWithOutcomesAsync("unhandled");
        }
    }

    // Persisted Xin.WorkflowBlock v1 instances still dispatch by their historical kind.
    protected virtual async ValueTask<(string, string[])> EvaluateAsync(ActivityExecutionContext context, WorkflowRow row,
        Dictionary<string, string> values, Func<string, string> expand)
    {
        return row.Kind switch
        {
            "Agent" or "Inference" => (await context.GetRequiredService<IWorkflowModel>().Invoke(row, expand(row.Text), context), ["done"]),
            "Condition" => ConditionBlock.Compare(row, expand),
            "Set variable" => SetVariableBlock.Assign(context, row, values, expand),
            "Parallel" => ("", WorkflowDesign.Ports(row)),
            _ => throw new InvalidDataException("unknown_block")
        };
    }

    private static void MarkBlocked(WorkflowDesign graph, IBlockState db, string run, string failed, string visit)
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

    protected static decimal Number(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

    private async ValueTask Resume(ActivityExecutionContext c)
    {
        var row = Row(c);
        await HumanAnswer(c, row, c.GetRequiredService<IBlockState>().QuestionAnswer(c.Id));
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

    protected static async ValueTask Follow(
        ActivityExecutionContext c,
        WorkflowRow row,
        string output,
        string[] exits
    )
    {
        var db = c.GetRequiredService<IBlockState>();
        var run = c.ExecutionRunId();
        var catalog = c.GetRequiredService<Catalog>();
        var graph = catalog.DesignFor(db.BlockVersion(run))!;
        var typed = graph.Data == null ? null : new TypedWorkflow(graph, catalog);
        if (typed != null)
        {
            if (row.Kind == "Parallel") output = "null";
            else if (row.Kind == "Confirmation") output = exits.Single() == "approve" ? "true" : "false";
            else if (row.Kind == "Choice" || row.Kind is "Text input" or "Agent" or "Inference" && row.ResponseSchema == null ||
                row.Kind == "Call workflow" && catalog.TryCallable(row.Tools![0], out var target) && target.Output.Type == "string")
                output = JsonSerializer.Serialize(output);
            var element = JsonSerializer.Deserialize<JsonElement>(output);
            typed.Output(row).Validate(element, row.Id + ".output");
            catalog.Secrets.Reject(output);
        }
        db.VisitOutput(c.Id, output);
        db.PutBlockValue(run, row.Id, output);
        var values = db.BlockValues(run);

        foreach (
            var route in graph
                .Rows.Single(r => r.Id == row.Id)
                .Routes.Where(r => exits.Contains(r.Id))
        )
        {
            var value = route.Value == null ? output : Expand(route.Value, values, row.Id);
            if (route.To == "$finish")
            {
                if (typed != null && route.Value != "")
                {
                    var returned = route.Return == null ? JsonSerializer.Deserialize<JsonElement>(output) : typed.Resolve(route.Return, values);
                    ValueSchema.Compile(graph.Data!.Result).Validate(returned, row.Id + ".return");
                    value = returned.GetRawText();
                    catalog.Secrets.Reject(value);
                    if (value.Length > 8192) throw new InvalidDataException("Workflow result exceeds size limit.");
                }
                if (route.Value != "")
                {
                    db.SetReply(run, c.Id);
                    c.WorkflowExecutionContext.Output["result"] = typed == null ? value : JsonSerializer.Deserialize<JsonElement>(value);
                }
            }
            else
                db.RouteInput(run, row.Id, route.To!, value, route.Grants);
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

    public static string Expand(string text, Dictionary<string, string> values, string block)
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
                if (id == "vars" && field.StartsWith("session.", StringComparison.Ordinal))
                    return values.GetValueOrDefault(key, "");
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
