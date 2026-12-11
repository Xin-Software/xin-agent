using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Workflows;
using Elsa.Extensions;
using Xin.Agent.Core;

namespace Xin.Agent.Workflows;

// Uses the owning native execution context and the native commit transaction. There
// is no external store, commit policy, or second mutable working-value dictionary.
public sealed class OperationalStorageDriver : IStorageDriver
{
    internal const string Tag = "xin-operational";
    private static VariablesDictionary Entries(StorageDriverContext context) =>
        context.ExecutionContext.Properties.GetOrAdd(WorkflowInstanceStorageDriver.VariablesDictionaryStateKey, () => new VariablesDictionary());
    public double Priority => 0;
    public IEnumerable<string> Tags => [Tag];

    public ValueTask WriteAsync(string id, object value, StorageDriverContext context)
    {
        if (value is not OperationalValue<JsonElement> operation)
            throw new InvalidDataException("Invalid native operational slot type.");
        // Serialize before replacing the persisted entry. Exceptions must abort the
        // native commit, never leave a stale entry and report a successful save.
        var json = JsonSerializer.SerializeToNode(operation, WorkflowDesign.Json);
        Entries(context)[id] = json!;
        return ValueTask.CompletedTask;
    }

    public ValueTask<object?> ReadAsync(string id, StorageDriverContext context)
    {
        if (!Entries(context).TryGetValue(id, out var node))
            throw new InvalidDataException("Missing persisted native operational slot.");
        // Present null denotes an absent slot. A successful null has a union envelope.
        return new(node == null ? (object?)null : node.Deserialize<OperationalValue<JsonElement>>(WorkflowDesign.Json));
    }

    public ValueTask DeleteAsync(string id, StorageDriverContext context)
    {
        // Elsa also calls Delete for uninitialised values during SaveVariables.
        // Keep an explicit absence marker so a lost entry cannot become absence.
        Entries(context)[id] = null!;
        return ValueTask.CompletedTask;
    }
}
