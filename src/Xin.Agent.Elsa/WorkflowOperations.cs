using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Xin.Agent.Core;

namespace Xin.Agent.Workflows;

public partial class WorkflowBlock
{
    private static BoundInputs Inputs(ActivityExecutionContext c, WorkflowDesign graph, WorkflowRow row, OperationalLookup? values = null)
    {
        var typed = new TypedWorkflow(graph, c.GetRequiredService<Catalog>());
        return Inputs(typed, row, values ?? WorkflowValues.ReadOperational(c), WorkflowValues.Continuations(c, graph, row));
    }

    internal static BoundInputs Inputs(TypedWorkflow typed, WorkflowRow row,
        IReadOnlyDictionary<string, OperationalValue<JsonElement>> values, UnsuccessfulInput[] continuations) =>
        Inputs(typed, row, key => values.TryGetValue(key, out var value) ? value : (OperationalValue<JsonElement>?)null, continuations);

    private static BoundInputs Inputs(TypedWorkflow typed, WorkflowRow row, OperationalLookup values, UnsuccessfulInput[] continuations)
    {
        var bindings = new List<KeyValuePair<string, ValueBinding>>();
        void Add(string id, ValueBinding? binding)
        {
            if (binding != null) bindings.Add(new(id, binding));
        }
        Add("value", row.Value);
        Add("right", row.Right);
        if (WorkflowDesign.Human(row.Kind) && row.Value == null) Add("value", new("template", JsonSerializer.SerializeToElement(row.Text)));
        foreach (var (id, binding) in row.InferenceSettings ?? []) Add("setting." + id, binding);
        IEnumerable<UnsuccessfulInput> Contributions() => continuations
            .Concat(bindings.SelectMany(p => typed.OperationalSources(p.Value, values)
                .Select(source => source with { Id = p.Key + ":" + source.Id }))).DistinctBy(p => p.Id);
        var bypass = Contributions().Any();
        var selected = row.Tools ?? [];
        if (row.InferenceSettings?.TryGetValue("tools", out var selection) == true)
        {
            // An unavailable/unsuccessful selector cannot make any configured tool applicable.
            selected = [];
            if (!typed.OperationalSources(selection, values).Any())
            {
                try
                {
                    if (typed.ResolveOperational(selection, values) is Successful<JsonElement> selectedValue)
                    {
                        TypedWorkflow.Settings["tools"].Validate(selectedValue.Value, "tools");
                        selected = selectedValue.Value.Deserialize<string[]>()!;
                    }
                }
                catch (InvalidDataException) when (bypass) { }
                catch (KeyNotFoundException) when (bypass) { }
            }
        }
        foreach (var tool in selected)
            foreach (var (id, binding) in row.ArgumentsFor(tool) ?? []) Add("tool." + tool + "." + id, binding);
        var unsuccessful = Contributions().ToArray();
        if (unsuccessful.Length > 0)
            return FunctionalInputs.Resolve(unsuccessful.Select(p => new OperationalInput(p.Id, true, p.Value)));
        return FunctionalInputs.Resolve(bindings.Select(p => new OperationalInput(p.Key, true, typed.ResolveOperational(p.Value, values))));
    }

    private static WorkflowRow Recover(ActivityExecutionContext c, WorkflowDesign graph, WorkflowRow row, OperationalFailure failure)
    {
        var values = WorkflowValues.ReadOperational(c, failure);
        var replacement = new TypedWorkflow(graph, c.GetRequiredService<Catalog>()).ResolveOperational(row.RecoveryInput!, values);
        if (replacement is not Successful<JsonElement> success) throw new InvalidOperationException("Recovery configuration did not produce an input.");
        var recovered = row with { Value = new("literal", success.Value), RecoveryInput = null, Text = "" };
        new TypedWorkflow(graph, c.GetRequiredService<Catalog>()).Input(recovered)?.Validate(success.Value, row.Id + ".recoveryInput");
        c.GetRequiredService<IBlockState>().BlockEvent(c.ExecutionRunId(), row.Id, c.Id, "operation.recovering", new { failure.Evidence });
        return recovered;
    }

    internal static async ValueTask Propagate(ActivityExecutionContext c, WorkflowRow row, OperationalValue<JsonElement> value, bool produced = false)
    {
        if (value is Successful<JsonElement>) throw new InvalidOperationException("Expected an unsuccessful operational case.");
        var db = c.GetRequiredService<IBlockState>();
        var run = c.ExecutionRunId();
        var graph = c.GetRequiredService<Catalog>().DesignFor(db.BlockVersion(run))!;
        if (c.GetRequiredService<IRunDispatch>().OperationUncertain(run, c.Id)) throw new InvalidOperationException("Uncertain operations cannot propagate normally.");
        var kind = value is OperationalFailure ? "failure" : "cancelled";
        var envelope = JsonSerializer.Serialize(value, WorkflowDesign.Json);
        EvidenceReference? Reference(FailureEvidence? evidence) => evidence == null ? null : new(evidence.RunId, evidence.VisitId);
        var origin = value switch
        {
            OperationalFailure failure => new OperationalOrigin(failure.Code, failure.Message, null, Reference(failure.Evidence)),
            OperationalCancelled cancelled => new OperationalOrigin(null, null, cancelled.SourceId, Reference(cancelled.Evidence)),
            _ => throw new InvalidOperationException("Expected an unsuccessful operational case.")
        };
        db.RecordOperationalResult(run, c.Id, value is OperationalFailure ? UnsuccessfulCase.Failure : UnsuccessfulCase.Cancelled, produced, origin);
        c.SetProperty("operationalCase", kind);
        db.VisitOutput(c.Id, JsonSerializer.Deserialize<JsonElement>(envelope).GetProperty("payload").GetRawText(), "operational", kind);
        if (row.Kind == "Return")
        {
            EnsureReturnSettled(c);
            db.SetReply(run, c.Id);
            db.PutBlockValue(run, "reply.operation", envelope);
            c.WorkflowExecutionContext.Output["operation"] = envelope;
            await c.CompleteActivityWithOutcomesAsync("done");
            return;
        }
        var routes = graph.Rows.Single(r => r.Id == row.Id).Routes;
        var application = routes.Where(r => r.Id is not ("failed" or "operational")).ToArray();
        if (row.Kind == "Parallel" && routes.All(r => r.Id != "operational"))
        {
            // A Parallel activates every declared branch; these outcomes are not alternatives.
            WorkflowValues.Output(c, graph, row, application.Select(r => r.Id).ToArray(), value);
            foreach (var branch in application)
                db.RouteInput(run, row.Id, branch.To!, "", branch.Grants, false);
            await c.CompleteActivityWithOutcomesAsync(application.Select(r => r.Id).ToArray());
            return;
        }
        var route = routes.SingleOrDefault(r => r.Id == "operational") ??
            (application.Length == 1 ? application[0] : throw new InvalidOperationException("An explicit operational continuation is required."));
        WorkflowValues.Output(c, graph, row, [route.Id], value);
        if (route.To == "$finish") throw new InvalidOperationException("Operational completion requires Return.");
        db.RouteInput(run, row.Id, route.To!, "", route.Grants, false);
        db.BlockEvent(run, row.Id, c.Id, "block.routed", new { row.Title, exit = route.Id, route.Label, destination = route.To });
        await c.CompleteActivityWithOutcomesAsync(route.Id);
    }

    internal static OperationalFailure Failure(ActivityExecutionContext context, string code, string? diagnostic) => new(
        diagnostic switch
        {
            "conversion" => "conversion_invalid",
            "tool_output" => "tool_output_invalid",
            "permission" => "permission_denied",
            "call_count" => "call_count_invalid",
            _ => code
        },
        diagnostic switch
        {
            "conversion" => "The value could not be converted to the requested type.",
            "tool_output" => "The tool returned a value incompatible with its output contract.",
            "permission" => "The required resource grant was denied.",
            "context_limit" => "The explicit Context exceeds the configured provider request limit. No model request was dispatched.",
            "call_count" => "Intelligent Dispatch requires exactly one callable selection. No children were admitted.",
            _ => "The operation could not satisfy its declared contract."
        }, new(context.ExecutionRunId(), context.Id));

    internal static bool KnownOperational(Exception error) => error.Data.Contains("xin.value") ||
        error.Data["xin.diagnostic"] is "permission" or "tool_output" or "conversion" or "call_count" or "context_limit";
}
