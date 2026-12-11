using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Xin.Agent.Core;

namespace Xin.Agent.Workflows;

// Elsa owns this checkpoint. Key presence, never a CLR default, determines initialization.
// Session values remain in the transactional cross-run store and are overlaid only when read.
public static class WorkflowValues
{
    private const string StateKey = "Xin:Values";

    private static Dictionary<string, JsonElement> State(ActivityExecutionContext context, WorkflowDesign graph)
    {
        var serialized = context.WorkflowExecutionContext.GetProperty<string>(StateKey);
        if (serialized != null) return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(serialized)!;
        var state = graph.Data!.Variables.Where(v => v.Scope == "run" && v.InitialValue.ValueKind != JsonValueKind.Undefined)
            .ToDictionary(v => v.Key, v => v.InitialValue);
        Save(context, state);
        return state;
    }

    private static void Save(ActivityExecutionContext context, Dictionary<string, JsonElement> state) =>
        context.WorkflowExecutionContext.SetProperty(StateKey, JsonSerializer.Serialize(state));

    public static Dictionary<string, string> Read(ActivityExecutionContext context)
    {
        var db = context.GetRequiredService<IBlockState>();
        var run = context.ExecutionRunId();
        var graph = context.GetRequiredService<Catalog>().DesignFor(db.BlockVersion(run))!;
        var persisted = db.BlockValues(run);
        if (!graph.UsesExplicitScheduling) return persisted;
        // Input is immutable admission data. Status markers and session state are not run values.
        var view = persisted.Where(p => p.Key == "input" || p.Key.StartsWith("vars.session.", StringComparison.Ordinal) ||
            p.Key.StartsWith("blocked.", StringComparison.Ordinal)).ToDictionary();
        view["$native"] = "true";
        var state = State(context, graph);
        foreach (var (key, value) in state)
        {
            if (key.StartsWith("$outcomes.", StringComparison.Ordinal)) continue;
            view[key] = value.GetRawText();
            if (state.TryGetValue("$outcomes." + key, out var outcomes))
                foreach (var outcome in outcomes.EnumerateArray())
                {
                    view["ports." + key + "." + outcome.GetString()] = value.GetRawText();
                    if (outcome.GetString() == "failed") { view.Remove(key); view["failure." + key] = value.GetRawText(); }
                }
        }
        return view;
    }

    internal static void Output(ActivityExecutionContext context, WorkflowDesign graph, WorkflowRow row, string[] outcomes, string value)
    {
        var state = State(context, graph);
        state.Remove("failure." + row.Id);
        var parsed = JsonSerializer.Deserialize<JsonElement>(value);
        state[row.Id] = parsed;
        state["$outcomes." + row.Id] = JsonSerializer.SerializeToElement(outcomes);
        Save(context, state);
    }

    internal static string Assign(ActivityExecutionContext context, WorkflowDesign graph, WorkflowVariable variable, JsonElement operand, bool add)
    {
        var state = State(context, graph);
        var schema = ValueSchema.Compile(variable.Schema);
        if (add)
        {
            if (!state.TryGetValue(variable.Key, out var current)) throw new InvalidDataException("Uninitialised arithmetic operand.");
            schema.Validate(current, variable.Key);
            operand = TypedWorkflow.Add(current, operand, schema.Type);
        }
        schema.Validate(operand, variable.Key);
        context.GetRequiredService<Catalog>().Secrets.Reject(operand.GetRawText());
        state[variable.Key] = operand;
        Save(context, state);
        return operand.GetRawText();
    }
}
