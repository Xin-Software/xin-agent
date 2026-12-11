// Frozen optimized checkpoint baseline from f6f3db2; qualification only.
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Xin.Agent.Core;

namespace Xin.Agent.Tests;

using Xin.Agent.Workflows;

// One authoritative run checkpoint. Admission/session values are read-only overlays.
internal static class CheckpointBaseline
{
    private const string StateKey = "Xin:Values";
    private static readonly object ParsedKey = new();
    private sealed record Parsed(string Serialized, Checkpoint State);
    internal sealed record Checkpoint(int Version, Dictionary<string, OperationalValue<JsonElement>> Values,
        Dictionary<string, string[]> Outcomes, Dictionary<string, string[]> Continuations);

    internal static Checkpoint State(ActivityExecutionContext context, WorkflowDesign graph)
    {
        var serialized = context.WorkflowExecutionContext.GetProperty<string>(StateKey);
        if (serialized != null)
        {
            // Native transient state is turn-local, reconstructible and never persisted.
            // Identity guards replacement/recovery without hashing the potentially large JSON.
            if (context.WorkflowExecutionContext.TransientProperties.TryGetValue(ParsedKey, out var cached) &&
                cached is Parsed parsed && ReferenceEquals(parsed.Serialized, serialized)) return parsed.State;
            var restored = JsonSerializer.Deserialize<Checkpoint>(serialized, WorkflowDesign.Json)!;
            if (restored.Version != 1 || restored.Values == null || restored.Outcomes == null || restored.Continuations == null)
                throw new InvalidDataException("Unsupported development value checkpoint; reset development state.");
            context.WorkflowExecutionContext.TransientProperties[ParsedKey] = new Parsed(serialized, restored);
            return restored;
        }
        var values = graph.Data!.Variables.Where(v => v.Scope == "run" && v.InitialValue.ValueKind != JsonValueKind.Undefined)
            .ToDictionary(v => v.Key, v => (OperationalValue<JsonElement>)new Successful<JsonElement>(v.InitialValue));
        var state = new Checkpoint(1, values, [], []);
        Save(context, state);
        return state;
    }

    private static void Save(ActivityExecutionContext context, Checkpoint state)
    {
        var serialized = JsonSerializer.Serialize(state, WorkflowDesign.Json);
        context.WorkflowExecutionContext.SetProperty(StateKey, serialized);
        context.WorkflowExecutionContext.TransientProperties[ParsedKey] = new Parsed(serialized, state);
    }

    // Never mutate a cached read view. A failed write must leave the persisted snapshot
    // and every existing reader unchanged. JsonElements and outcome arrays are immutable.
    private static Checkpoint Writable(Checkpoint state) => state with
    {
        Values = new(state.Values),
        Outcomes = new(state.Outcomes),
        Continuations = new(state.Continuations)
    };

    internal static Dictionary<string, OperationalValue<JsonElement>> ReadOperational(ActivityExecutionContext context)
    {
        var db = context.GetRequiredService<IBlockState>();
        var graph = context.GetRequiredService<Catalog>().DesignFor(db.BlockVersion(context.ExecutionRunId()))!;
        var view = db.BlockValues(context.ExecutionRunId()).Where(p => p.Key == "input" || p.Key.StartsWith("vars.session.", StringComparison.Ordinal))
            .ToDictionary(p => p.Key, p => (OperationalValue<JsonElement>)new Successful<JsonElement>(JsonSerializer.Deserialize<JsonElement>(p.Value)));
        var state = State(context, graph);
        foreach (var (key, value) in state.Values)
        {
            view[key] = value;
            foreach (var outcome in state.Outcomes.GetValueOrDefault(key) ?? [])
            {
                view["ports." + key + "." + outcome] = value;
                if (outcome == "failed") view["failure." + key] = value;
            }
        }
        return view;
    }

    public static Dictionary<string, string> Read(ActivityExecutionContext context)
    {
        var view = new Dictionary<string, string> { ["$native"] = "true" };
        foreach (var (key, value) in ReadOperational(context))
            if (value is Successful<JsonElement> success) view[key] = success.Value.GetRawText();
        return view;
    }

    internal static UnsuccessfulInput[] Continuations(ActivityExecutionContext context, WorkflowDesign graph, WorkflowRow row)
    {
        var state = State(context, graph);
        return (state.Continuations.GetValueOrDefault(row.Id) ?? []).Order(StringComparer.Ordinal)
            .Select(source => new UnsuccessfulInput("execution." + source, state.Values[source])).ToArray();
    }

    internal static void Output(ActivityExecutionContext context, WorkflowDesign graph, WorkflowRow row, string[] outcomes, string value) =>
        Output(context, graph, row, outcomes, new Successful<JsonElement>(JsonSerializer.Deserialize<JsonElement>(value)));

    internal static void Output(ActivityExecutionContext context, WorkflowDesign graph, WorkflowRow row, string[] outcomes, OperationalValue<JsonElement> value)
    {
        var state = Writable(State(context, graph));
        state.Values[row.Id] = value;
        state.Outcomes[row.Id] = outcomes;
        // Explicit operational continuations transport provenance, not ordinary application data.
        if (value is not Successful<JsonElement>)
            foreach (var route in graph.Rows.Single(r => r.Id == row.Id).Routes.Where(r => outcomes.Contains(r.Id) && r.To != "$finish"))
                state.Continuations[route.To!] = (state.Continuations.GetValueOrDefault(route.To!) ?? []).Append(row.Id).Distinct().ToArray();
        Save(context, state);
    }

    internal static string Assign(ActivityExecutionContext context, WorkflowDesign graph, WorkflowVariable variable, JsonElement operand, bool add)
    {
        var state = State(context, graph);
        var schema = ValueSchema.Compile(variable.Schema);
        if (add)
        {
            if (!state.Values.TryGetValue(variable.Key, out var current) || current is not Successful<JsonElement> success)
                throw new InvalidDataException("Uninitialised arithmetic operand.");
            schema.Validate(success.Value, variable.Key);
            operand = TypedWorkflow.Add(success.Value, operand, schema.Type);
        }
        schema.Validate(operand, variable.Key);
        context.GetRequiredService<Catalog>().Secrets.Reject(operand.GetRawText());
        state = Writable(state);
        state.Values[variable.Key] = new Successful<JsonElement>(operand);
        Save(context, state);
        return operand.GetRawText();
    }
}
