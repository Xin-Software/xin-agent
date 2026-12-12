using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Memory;
using Xin.Agent.Core;

namespace Xin.Agent.Workflows;

// Native invocation memory is authoritative. Only outcome/source identities are
// persisted separately; neither aliases nor continuations duplicate value payloads.
public static class WorkflowValues
{
    internal const string Format = "Xin:NativeValues";
    private static string Slot(string key) => "xin.value." + key;
    private static IEnumerable<string> Keys(WorkflowDesign graph) => graph.Rows.SelectMany(row => row.Routes.Select(route => TypedWorkflow.PortKey(row, route.Id)))
        .Concat(graph.Rows.Where(r => r.IsCustomAi).Select(r => "working." + r.Id))
        .Concat(graph.Data!.Variables.Where(v => v.Scope == "run").Select(v => v.Key));
    private static ActivityExecutionContext Owner(ActivityExecutionContext context)
    {
        var owner = context;
        while (owner.GetProperty<int>(Format) != 1 && owner.ParentActivityExecutionContext != null) owner = owner.ParentActivityExecutionContext;
        if (context.WorkflowExecutionContext.Properties.ContainsKey("Xin:Values") || owner.GetProperty<int>(Format) != 1)
            throw new InvalidDataException("Incompatible development value state. Reset development state explicitly before resuming.");
        return owner;
    }

    internal static void Initialize(ActivityExecutionContext owner, WorkflowDesign graph)
    {
        if (owner.WorkflowExecutionContext.Properties.ContainsKey("Xin:Values"))
            throw new InvalidDataException("Incompatible development value state; explicit reset required.");
        if (owner.GetProperty<int>(Format) == 1) return;
        foreach (var key in Keys(graph))
        {
            var variable = new Variable<OperationalValue<JsonElement>?> { Id = Slot(key), Name = Slot(key), StorageDriverType = typeof(OperationalStorageDriver) };
            owner.DynamicVariables.Add(variable);
            var block = owner.ExpressionExecutionContext.Memory.Declare(variable);
            var declaration = graph.Data!.Variables.SingleOrDefault(v => v.Key == key);
            if (declaration != null && declaration.InitialValue.ValueKind != JsonValueKind.Undefined)
                block.Value = (OperationalValue<JsonElement>)new Successful<JsonElement>(declaration.InitialValue);
        }
        owner.SetProperty(Format, 1);
    }

    internal static void ValidateRestored(ActivityExecutionContext owner, WorkflowDesign graph)
    {
        if (owner.GetProperty<int>(Format) != 1) throw new InvalidDataException("Unsupported native value format.");
        var expected = Keys(graph).Select(Slot).ToHashSet(StringComparer.Ordinal);
        var slots = owner.DynamicVariables.Where(v => v.Id.StartsWith("xin.value.", StringComparison.Ordinal)).ToArray();
        if (!expected.SetEquals(slots.Select(v => v.Id)) || slots.Length != expected.Count ||
            slots.Any(v => v.GetType() != typeof(Variable<OperationalValue<JsonElement>?>) || v.StorageDriverType != typeof(OperationalStorageDriver)))
            throw new InvalidDataException("Invalid persisted native slot declarations.");
    }

    private static bool TryRead(ActivityExecutionContext context, string key, out OperationalValue<JsonElement> value)
    {
        var owner = Owner(context);
        if (key.StartsWith("failure.", StringComparison.Ordinal)) key = "ports." + key[8..] + ".failed";
        else if (!key.StartsWith("ports.", StringComparison.Ordinal) && !key.StartsWith("vars.", StringComparison.Ordinal) && !key.StartsWith("working.", StringComparison.Ordinal))
        {
            // Existing single-output source notation resolves to its selected real port.
            var outcome = Names(owner, "outcome." + key).FirstOrDefault();
            if (outcome == null) { value = default; return false; }
            key = "ports." + key + "." + outcome;
        }
        if (owner.ExpressionExecutionContext.Memory.TryGetBlock(Slot(key), out var block))
        {
            if (block.Value == null) { value = default; return false; }
            if (block.Value is not OperationalValue<JsonElement> operation) throw new InvalidDataException("Invalid operational memory slot.");
            value = operation;
            return true;
        }
        value = default;
        return false;
    }

    private static string[] Names(ActivityExecutionContext owner, string key) => owner.GetProperty<string[]>("Xin:" + key) ?? [];
    private static void Set(ActivityExecutionContext context, string key, OperationalValue<JsonElement> value)
    {
        if (value.Value == null) throw new JsonException("Uninitialised operational union.");
        var owner = Owner(context);
        if (!owner.ExpressionExecutionContext.Memory.TryGetBlock(Slot(key), out var block)) throw new InvalidDataException("Undeclared native value slot.");
        block.Value = value;
    }

    public static JsonElement WorkingContext(ActivityExecutionContext context, string activity) =>
        TryRead(context, "working." + activity, out var value) && value is Successful<JsonElement> success
            ? success.Value : throw new InvalidDataException("Missing working Context.");

    public static void WorkingContext(ActivityExecutionContext context, string activity, JsonElement value)
    {
        ContextContract.Validate(value);
        Set(context, "working." + activity, new Successful<JsonElement>(value.Clone()));
    }

    internal static OperationalLookup ReadOperational(ActivityExecutionContext context, OperationalFailure? error = null) => new View(context, error).Read;

    // Each execution reads only the slots its selected bindings actually reference.
    private sealed class View(ActivityExecutionContext context, OperationalFailure? error)
    {
        private readonly Dictionary<string, OperationalValue<JsonElement>> admission = [];
        public OperationalValue<JsonElement>? Read(string key)
        {
            if (key == "error" && error != null) return new Successful<JsonElement>(JsonSerializer.SerializeToElement(error, WorkflowDesign.Json));
            if (key == "input" || key.StartsWith("vars.session.", StringComparison.Ordinal))
            {
                if (admission.TryGetValue(key, out var cached)) return cached;
                var db = context.GetRequiredService<IBlockState>();
                if (db.BlockValue(context.ExecutionRunId(), key) is not { } serialized) return null;
                OperationalValue<JsonElement> value = new Successful<JsonElement>(JsonSerializer.Deserialize<JsonElement>(serialized));
                admission[key] = value;
                return value;
            }
            return TryRead(context, key, out var result) ? result : (OperationalValue<JsonElement>?)null;
        }
    }

    internal static UnsuccessfulInput[] Continuations(ActivityExecutionContext context, WorkflowDesign graph, WorkflowRow row) =>
        Names(Owner(context), "continuation." + row.Id).Order(StringComparer.Ordinal)
            .Select(source => new UnsuccessfulInput("execution." + source,
                TryRead(context, source, out var value) ? value : throw new InvalidDataException("Missing operational continuation source."))).ToArray();

    internal static void Output(ActivityExecutionContext context, WorkflowDesign graph, WorkflowRow row, string[] outcomes, OperationalValue<JsonElement> value)
    {
        var owner = Owner(context);
        var declared = graph.Rows.Single(r => r.Id == row.Id).Routes;
        if (outcomes.Any(outcome => !declared.Any(route => route.Id == outcome))) throw new InvalidDataException("Undeclared output port.");
        foreach (var route in declared)
        {
            var key = TypedWorkflow.PortKey(row, route.Id);
            if (outcomes.Contains(route.Id)) Set(context, key, value);
            else if (owner.ExpressionExecutionContext.Memory.TryGetBlock(Slot(key), out var block)) block.Value = null;
        }
        owner.SetProperty("Xin:outcome." + row.Id, outcomes);
        if (value is not Successful<JsonElement>)
            foreach (var route in declared.Where(r => outcomes.Contains(r.Id) && r.To != "$finish"))
                owner.SetProperty("Xin:continuation." + route.To, Names(owner, "continuation." + route.To).Append(TypedWorkflow.PortKey(row, route.Id)).Distinct().ToArray());
    }

    internal static string Assign(ActivityExecutionContext context, WorkflowDesign graph, WorkflowVariable variable, JsonElement operand, bool add)
    {
        var schema = ValueSchema.Compile(variable.Schema);
        if (add)
        {
            if (!TryRead(context, variable.Key, out var current) || current is not Successful<JsonElement> success)
                throw new InvalidDataException("Uninitialised arithmetic operand.");
            schema.Validate(success.Value, variable.Key);
            operand = TypedWorkflow.Add(success.Value, operand, schema.Type);
        }
        schema.Validate(operand, variable.Key);
        context.GetRequiredService<Catalog>().Secrets.Reject(operand.GetRawText());
        Set(context, variable.Key, new Successful<JsonElement>(operand));
        return operand.GetRawText();
    }
}
