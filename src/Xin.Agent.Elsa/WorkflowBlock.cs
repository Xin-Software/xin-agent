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
        JsonSerializer.Deserialize<WorkflowRow>(c.GetProperty<string>("configuredRow") ?? Settings.Get(c)!, WorkflowDesign.Json)!;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext c)
    {
        var row = Row(c);
        var db = c.GetRequiredService<IBlockState>();
        var run = c.ExecutionRunId();
        var number = db.BeginVisit(run, c.Id, row);
        db.BlockEvent(run, row.Id, c.Id, "block.started", new { row.Title, number });
        var graph = c.GetRequiredService<Catalog>().DesignFor(db.BlockVersion(run))!;
        if (WorkflowCancellation.Requested(c, row))
        {
            await WorkflowCancellation.Cancel(c);
            return;
        }
        var values = WorkflowValues.Read(c);
        try
        {
            if (values.ContainsKey("blocked." + row.Id))
            {
                await c.CompleteActivityWithOutcomesAsync("blocked");
                return;
            }
            var typed = graph.Data == null ? null : new TypedWorkflow(graph, c.GetRequiredService<Catalog>());
            if (typed != null && c.GetProperty<string>("configuredRow") == null &&
                (row.InferenceSettings is { Count: > 0 } || row.ToolArguments is { Count: > 0 } || row.BoundArguments is { Count: > 0 }))
            {
                row = typed.Configure(row, values);
                c.GetRequiredService<Catalog>().Secrets.Reject(JsonSerializer.Serialize(row, WorkflowDesign.Json));
                c.SetProperty("configuredRow", JsonSerializer.Serialize(row, WorkflowDesign.Json));
            }
            var expanded = new Dictionary<string, string>(StringComparer.Ordinal);
            string Input(string text)
            {
                if (expanded.TryGetValue(text, out var previous)) return previous;
                string value;
                string? evidence = null;
                if (typed == null) value = ResolveInput(c, text, values, row.Id);
                else if (row.Value == null) value = WorkflowDesign.Human(row.Kind)
                    ? typed.Resolve(new ValueBinding("template", JsonSerializer.SerializeToElement(text)), values).GetString()! : text;
                else
                {
                    var input = typed.Resolve(row.Value, values);
                    typed.Input(row)?.Validate(input, row.Id + ".input");
                    evidence = input.GetRawText();
                    if (row.Kind == "Call workflow" && c.GetRequiredService<Catalog>().TryCallable(row.Tools![0], out var callable))
                        value = callable.Input.Encode(input);
                    else value = WorkflowDesign.Human(row.Kind) || row.Kind is "Agent" or "Inference" ? input.GetString()! : input.GetRawText();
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
            if (this is LoopBlock loop)
            {
                var input = typed!.Resolve(row.Value!, values);
                typed.Input(row)!.Validate(input, row.Id + ".input");
                await loop.Start(c, input);
                return;
            }
            if (row.Kind == "Cancel")
            {
                await WorkflowCancellation.Signal(c, graph, row);
                await Follow(c, row, "null", ["done"]);
                return;
            }
            if (row.Kind == "Race")
            {
                var winnerKey = "Xin:Race:" + row.Id;
                if (c.WorkflowExecutionContext.GetProperty<string>(winnerKey) != null)
                {
                    await c.CompleteActivityWithOutcomesAsync("ignored");
                    return;
                }
                var predecessor = c.SchedulingActivityId;
                var contribution = typed!.RaceInputs(row).SingleOrDefault(p => p.Row.Id == predecessor);
                if (contribution.Row == null) throw new InvalidDataException("Unknown Race contribution.");
                var value = typed.Resolve(new("reference", Source: TypedWorkflow.PortKey(contribution.Row, contribution.Route.Id)), values);
                var port = WorkflowOutcome.PortId(row.Id, contribution.Row.Id);
                c.WorkflowExecutionContext.SetProperty(winnerKey, JsonSerializer.Serialize(new { visit = c.Id, source = predecessor, port }));
                await WorkflowCancellation.Signal(c, graph, row);
                await Follow(c, row, value.GetRawText(), [port]);
                return;
            }
            if (row.Kind == "Wait for settlement")
            {
                var key = "Xin:Settlement:" + row.Id;
                var leader = c.WorkflowExecutionContext.GetProperty<string>(key);
                if (leader != null && leader != c.Id)
                {
                    await c.CompleteActivityWithOutcomesAsync("ignored");
                    return;
                }
                c.WorkflowExecutionContext.SetProperty(key, c.Id);
                if (WorkflowCancellation.Settled(c)) await Follow(c, row, "null", ["done"]);
                else c.CreateBookmark(new CreateBookmarkArgs { BookmarkName = WorkflowCancellation.SettlementBookmark, Callback = ResumeSettlement });
                return;
            }
            if (typed != null && row.Kind == "Workflow Input")
            {
                var admitted = typed.Resolve(new ValueBinding("reference", Source: "input"), values);
                await Follow(c, row, admitted.GetRawText(), ["done"]);
                return;
            }
            if (typed != null && row.Kind == "Return")
            {
                var returned = typed.Resolve(row.Value!, values);
                typed.Input(row)!.Validate(returned, row.Id + ".input");
                EnsureReturnSettled(c);
                db.VisitInput(c.Id, "input", returned.GetRawText());
                await Follow(c, row, returned.GetRawText(), ["done"]);
                return;
            }
            if (typed != null && row.Kind == "Set variable")
            {
                var operand = typed.Resolve(row.Value!, values);
                db.VisitInput(c.Id, "input", operand.GetRawText());
                var variable = typed.Variable(row);
                var assigned = graph.UsesExplicitScheduling && variable.Scope == "run"
                    ? WorkflowValues.Assign(c, graph, variable, operand, row.Op == "add")
                    : db.AssignTypedVariable(run, c.Id, variable, operand, row.Op == "add");
                await Follow(c, row, assigned, ["done"]);
                return;
            }
            if (typed != null && row.Kind == "Condition")
            {
                var left = typed.Resolve(row.Value!, values);
                var right = row.Right == null ? default : typed.Resolve(row.Right, values);
                if (row.Right != null) TypedWorkflow.Comparison(typed.SourceSchema(row.Value!.Source!)).Validate(right, row.Id + ".right");
                db.VisitInput(c.Id, "input", left.GetRawText());
                if (row.Right != null) db.VisitInput(c.Id, "operand", right.GetRawText());
                bool matches = row.Op switch
                {
                    "isNull" => left.ValueKind == JsonValueKind.Null,
                    "isNotNull" => left.ValueKind != JsonValueKind.Null,
                    "greater" => left.GetDecimal() > right.GetDecimal(),
                    "atLeast" => left.GetDecimal() >= right.GetDecimal(),
                    "equals" => JsonElement.DeepEquals(left, right),
                    _ => throw new InvalidDataException("Unsupported comparison.")
                };
                var outcome = matches ? "true" : "false";
                await Follow(c, row, outcome, [outcome]);
                return;
            }
            if (typed != null && row.Kind is "Construct Object" or "Construct Array" or "Convert" or "Fallback" or "Format text")
            {
                var result = typed.Resolve(row.Value!, values);
                typed.Output(row).Validate(result, row.Id + ".result");
                await Follow(c, row, result.GetRawText(), ["done"]);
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
                if (!(typed?.ProjectsCallableOutcomes(row) == true ? typed.DeclaredOutcomes(row).Any(o => o.Id == result.Outcome) : descriptor.Exits.Contains(result.Outcome)) || result.Output.Length > 8192)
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
                        : row.Routes.Where(r => r.Id != "failed").Select(r => typed != null && row.Kind == "Choice" ? r.Id : r.Label).ToArray();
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
            await Fail(c, row, graph.Data != null && e.Data.Contains("xin.value") ? e.Message : e.GetType().Name,
                e.Data.Contains("xin.value") ? "contract_invalid" : "activity_failed", e.Data["xin.diagnostic"] as string);
        }
    }

    private async ValueTask ResumeSettlement(ActivityExecutionContext context)
    {
        if (!WorkflowCancellation.Settled(context)) throw new InvalidOperationException("operations_not_settled");
        await Follow(context, Row(context), "null", ["done"]);
    }

    private static void EnsureReturnSettled(ActivityExecutionContext context)
    {
        var execution = context.WorkflowExecutionContext;
        var ancestors = new HashSet<string>();
        for (var current = context; current != null; current = current.ParentActivityExecutionContext)
            ancestors.Add(current.Id);
        if (execution.Scheduler.HasAny || execution.Bookmarks.Count != 0 ||
            execution.ActivityExecutionContexts.Any(c => !ancestors.Contains(c.Id) && c.Status is ActivityStatus.Pending or ActivityStatus.Running or ActivityStatus.Faulted))
            throw new InvalidOperationException("return_has_outstanding_execution");
        var run = context.ExecutionRunId();
        var dispatch = context.GetRequiredService<IRunDispatch>();
        if (dispatch.IsCancelling(run) || dispatch.Ambiguous(run) || context.GetRequiredService<IWorkflowInvocations>().HasUnsettledChildren(run))
            throw new InvalidOperationException("return_has_unsettled_operations");
    }

    protected virtual string ResolveInput(ActivityExecutionContext context, string text, Dictionary<string, string> values, string block) => Expand(text, values, block);

    protected virtual ValueTask<bool> Defer(ActivityExecutionContext context, WorkflowRow row, string input) =>
        ValueTask.FromResult(false);

    protected static async ValueTask Fail(ActivityExecutionContext c, WorkflowRow row, string reason, string code = "activity_failed", string? diagnostic = null)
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
        if (row.Routes.Any(r => r.Id == "failed") && (graph.Data == null || reason is not ("child_cancelled" or "child_interrupted" or "child_uncertain")) && !c.GetRequiredService<IRunDispatch>().IsCancelling(run) && !c.GetRequiredService<IRunDispatch>().Ambiguous(run))
        {
            var message = (diagnostic, code, reason) switch
            {
                ("call_count", _, _) => "Inference accepts one callable result per response. No children were admitted.",
                ("conversion", _, _) => "The value could not be converted to the requested type.",
                ("permission", _, _) => "The required resource grant was denied.",
                ("tool_output", _, _) => "The tool returned a value incompatible with its output contract.",
                (_, "contract_invalid", _) => "A value did not satisfy its declared contract.",
                (_, "child_failed", _) => "The callable workflow failed or returned an invalid result.",
                (_, _, "approval_denied") => "The required tool approval was denied.",
                _ => "The activity could not complete."
            };
            var error = graph.Data == null ? "" : JsonSerializer.Serialize(new { code, message, evidence = new { runId = run, visitId = c.Id } });
            await Follow(c, row, error, ["failed"]);
        }
        else
        {
            db.PutBlockValue(run, "failed." + row.Id, "true");
            if (graph.UsesExplicitScheduling)
                throw new InvalidOperationException("Unhandled workflow activity failure.");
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

    protected static async ValueTask ResumeChecked(ActivityExecutionContext c, WorkflowRow row, Func<ValueTask> resume)
    {
        try { await resume(); }
        catch (Exception error) when (error is not OperationCanceledException && !c.CancellationToken.IsCancellationRequested &&
            c.GetRequiredService<Catalog>().UsesTypedData(c.GetRequiredService<IBlockState>().BlockVersion(c.ExecutionRunId())))
        {
            await Fail(c, row, error.GetType().Name, error.Data.Contains("xin.value") ? "contract_invalid" : "activity_failed", error.Data["xin.diagnostic"] as string);
        }
    }

    private async ValueTask Resume(ActivityExecutionContext c)
    {
        var row = Row(c);
        await ResumeChecked(c, row, () => HumanAnswer(c, row, c.GetRequiredService<IBlockState>().QuestionAnswer(c.Id)));
    }

    private static async ValueTask HumanAnswer(
        ActivityExecutionContext c,
        WorkflowRow row,
        string answer
    )
    {
        var typedChoice = row.Kind == "Choice" && c.GetRequiredService<Catalog>().UsesTypedData(
            c.GetRequiredService<IBlockState>().BlockVersion(c.ExecutionRunId()));
        var exit =
            row.Kind == "Text input"
                ? "done"
                : row.Routes.FirstOrDefault(r => (typedChoice ? r.Id : r.Label) == answer && r.Id != "failed")?.Id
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
        var failure = typed != null && exits is ["failed"];
        if (graph.UsesExplicitScheduling && (exits.Distinct().Count() != exits.Length ||
            (row.Kind == "Parallel" && !failure
                ? !exits.ToHashSet().SetEquals(row.Routes.Where(r => r.Id != "failed").Select(r => r.Id))
                : exits.Length != 1)))
            throw new InvalidDataException("Only Parallel may activate multiple execution outcomes.");
        if (typed != null && !failure)
        {
            if (row.Kind == "Parallel") output = "null";
            else if (row.Kind == "Confirmation") output = exits.Single() == "approve" ? "true" : "false";
            else if (row.Kind == "Choice") output = row.Routes.Single(r => r.Id == exits.Single()).Output?.Value.GetRawText()
                ?? throw new InvalidDataException("Missing Choice output value.");
            else if ((row.Kind is "Text input" or "Agent" || row.Kind == "Inference" && (row.ToolAssignmentIds == null || exits is ["response"])) && row.ResponseSchema == null ||
                row.Kind == "Call workflow" && catalog.TryCallable(row.Tools![0], out var target) && target.Outcomes == null && target.Output!.Type == "string")
                output = JsonSerializer.Serialize(output);
            var element = JsonSerializer.Deserialize<JsonElement>(output);
            foreach (var exit in exits) typed.Output(row, exit).Validate(element, row.Id + "." + exit);
            catalog.Secrets.Reject(output);
        }
        if (typed != null && failure) TypedWorkflow.Failure.Validate(JsonSerializer.Deserialize<JsonElement>(output));
        db.VisitOutput(c.Id, output);
        if (graph.UsesExplicitScheduling) WorkflowValues.Output(c, graph, row, exits, output);
        else db.PutBlockValue(run, failure ? "failure." + row.Id : row.Id, output);
        var values = WorkflowValues.Read(c);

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
                    (row.Kind == "Return" ? typed.ReturnContract(row) : ValueSchema.Compile(graph.Data!.Result)).Validate(returned, row.Id + ".return");
                    value = returned.GetRawText();
                    catalog.Secrets.Reject(value);
                    if (value.Length > 8192) throw new InvalidDataException("Workflow result exceeds size limit.");
                }
                if (route.Value != "")
                {
                    db.SetReply(run, c.Id, row.Kind == "Return" && graph.Callable?.Outcomes != null ? row.Outcome : null);
                    c.WorkflowExecutionContext.Output["result"] = typed == null ? value : JsonSerializer.Deserialize<JsonElement>(value);
                }
            }
            else
                db.RouteInput(run, row.Id, route.To!, value, route.Grants, !graph.UsesExplicitScheduling);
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
