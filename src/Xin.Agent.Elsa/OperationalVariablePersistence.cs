using Elsa.Extensions;
using Xin.Agent.Core;
using Elsa.Workflows;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace Xin.Agent.Workflows;

// Elsa's default manager logs and suppresses restoration errors. Restore our strict
// slots outside that catch; retain native handling for other Elsa/module variables.
public sealed class OperationalVariablePersistence(
    IStorageDriverManager drivers, ILogger<VariablePersistenceManager> logger) : IVariablePersistenceManager
{
    private static readonly object FailedRestoration = new();
    private readonly VariablePersistenceManager native = new(drivers, logger);

    public async Task LoadVariablesAsync(WorkflowExecutionContext context, IEnumerable<string>? excludeTags = null)
    {
        try { await LoadStrict(context, excludeTags); }
        catch
        {
            // Elsa's outer engine handler can still attempt a commit after a load
            // exception. Never persist a partially restored register as fresh state.
            context.TransientProperties[FailedRestoration] = true;
            throw;
        }
    }

    private async Task LoadStrict(WorkflowExecutionContext context, IEnumerable<string>? excludeTags)
    {
        if (context.Properties.ContainsKey("Xin:Values"))
            throw new InvalidDataException("Incompatible development value state; explicit reset required.");
        foreach (var owner in context.ActivityExecutionContexts.Where(c => c.Properties.ContainsKey(WorkflowValues.Format) ||
            context.ServiceProvider.GetService<Catalog>() != null &&
            c.Activity is Elsa.Workflows.Activities.Flowchart.Activities.Flowchart && c.Activity.Id == "root"))
        {
            var graph = context.GetRequiredService<Catalog>().DesignFor(context.GetRequiredService<IBlockState>().BlockVersion(context.Id))
                ?? throw new InvalidDataException("Pinned workflow contract is unavailable.");
            WorkflowValues.ValidateRestored(owner, graph);
        }
        var excluded = (excludeTags ?? []).ToArray();
        await native.LoadVariablesAsync(context, excluded.Append(OperationalStorageDriver.Tag));
        if (excluded.Contains(OperationalStorageDriver.Tag)) return;
        var driver = drivers.Get(typeof(OperationalStorageDriver)) ?? throw new InvalidOperationException("Operational storage driver is unavailable.");
        foreach (var activity in context.ActivityExecutionContexts)
            foreach (var variable in activity.Variables.Where(v => v.StorageDriverType == typeof(OperationalStorageDriver)))
            {
                var value = await driver.ReadAsync(variable.Id, new(activity, variable, context.CancellationToken));
                // No ObjectConverter or permissive CLR conversion at this boundary.
                var register = activity.ExpressionExecutionContext.Memory;
                if (!register.TryGetBlock(variable.Id, out var block)) block = register.Declare(variable);
                block.Value = value;
            }
    }

    public async Task SaveVariablesAsync(WorkflowExecutionContext context)
    {
        if (context.TransientProperties.ContainsKey(FailedRestoration))
            throw new InvalidDataException("Cannot commit an invalid native value state.");
        try { await native.SaveVariablesAsync(context); }
        catch { context.TransientProperties[FailedRestoration] = true; throw; }
    }
    public Task DeleteVariablesAsync(ActivityExecutionContext context, IEnumerable<string>? includeTags = null) => native.DeleteVariablesAsync(context, includeTags);
    public Task DeleteVariablesAsync(WorkflowExecutionContext context, IEnumerable<string>? includeTags = null) => native.DeleteVariablesAsync(context, includeTags);
}
