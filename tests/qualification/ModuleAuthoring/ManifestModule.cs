using Xin.Agent.Core;
using Xin.Agent.Workflows;
using System.Text.Json;
using System.ComponentModel.DataAnnotations;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;

namespace Qualification;

public sealed record ManifestItem(string Name, int Bytes);

[Activity("Qualification")]
[FlowNode("Accepted", "Rejected")]
public sealed class CheckManifest : ModuleActivity<ManifestItem[], string>
{
    [Input(DefaultValue = 1024)]
    [Range(1, 1048576)]
    public Input<int> MaximumBytes { get; set; } = default!;

    [Input(DefaultValue = false)]
    public Input<bool> AllowEmpty { get; set; } = default!;

    protected override ValueTask<(string Result, string Outcome)> Evaluate(ActivityExecutionContext context, ManifestItem[] input)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        foreach (var item in input)
        {
            var name = item.Name;
            var bytes = item.Bytes;
            if (string.IsNullOrWhiteSpace(name) || !names.Add(name) || bytes < 0)
            {
                return ValueTask.FromResult(("Invalid manifest", "Rejected"));
            }
            total += bytes;
        }
        if (names.Count == 0 && !AllowEmpty.Get(context)) return ValueTask.FromResult(("Empty manifest", "Rejected"));
        return total <= MaximumBytes.Get(context)
            ? ValueTask.FromResult(($"Accepted {names.Count} artifacts, {total} bytes", "Accepted"))
            : ValueTask.FromResult(("Size limit exceeded", "Rejected"));
    }
}

[Activity("Qualification")]
[FlowNode("Done")]
public sealed class PositiveCount : ModuleActivity<int, bool>
{
    protected override ValueTask<(bool Result, string Outcome)> Evaluate(ActivityExecutionContext context, int input) =>
        ValueTask.FromResult((input > 0, "Done"));
}

[Activity("Qualification")]
[FlowNode("Done")]
public sealed class CooperativeDelay : ModuleActivity<int, int>
{
    protected override async ValueTask<(int Result, string Outcome)> Evaluate(ActivityExecutionContext context, int input)
    {
        await Task.Delay(input, OperationTokens.Token(context));
        return (input, "Done");
    }
}

[Activity("Qualification")]
[FlowNode("Done")]
public sealed class SettlingDelay : ModuleActivity<int, int>
{
    protected override async ValueTask<(int Result, string Outcome)> Evaluate(ActivityExecutionContext context, int input)
    {
        // Simulate an operation which has already committed and cannot undo its completion.
        await Task.Delay(input);
        return (input, "Done");
    }
}

[Activity("Qualification")]
[FlowNode("Done")]
public sealed class UnexpectedFault : ModuleActivity<int, int>
{
    protected override async ValueTask<(int Result, string Outcome)> Evaluate(ActivityExecutionContext context, int input)
    {
        await Task.Delay(50);
        throw new InvalidOperationException("Qualification integrity fault");
    }
}

public enum Severity { Info, Warning }
public sealed record Finding(Severity Severity, string Message);
public sealed class ReviewBatch
{
    public required Finding[] Findings { get; init; }
    [Range(1, 10)]
    public int? Limit { get; init; }
    public List<string>? Tags { get; init; }
}

[Activity("Qualification")]
[FlowNode("Done")]
public sealed class CountFindings : ModuleActivity<ReviewBatch, int>
{
    protected override ValueTask<(int Result, string Outcome)> Evaluate(ActivityExecutionContext context, ReviewBatch input) =>
        input.Limit is { } limit && input.Findings.Length > limit
            ? throw new InvalidDataException("Batch exceeds configured limit.")
            : ValueTask.FromResult((input.Findings.Length, "Done"));
}

[Activity("Qualification")]
[FlowNode("Done")]
public sealed class UnsupportedDate : ModuleActivity<DateTime, bool>
{
    protected override ValueTask<(bool Result, string Outcome)> Evaluate(ActivityExecutionContext context, DateTime input) =>
        ValueTask.FromResult((true, "Done"));
}

public sealed record ValidatedLabel([property: MinLength(2)] string Label);

[Activity("Qualification")]
[FlowNode("Done")]
public sealed class CheckLabel : ModuleActivity<ValidatedLabel, bool>
{
    protected override ValueTask<(bool Result, string Outcome)> Evaluate(ActivityExecutionContext context, ValidatedLabel input) =>
        ValueTask.FromResult((true, "Done"));
}

internal sealed class ManifestModule(bool grant, bool unsupported = false, bool unsupportedAttribute = false) : IXinModule, IConfigurableModule
{
    public string Section => "manifest";
    public IReadOnlyDictionary<string, ModuleSetting> Settings { get; } = new Dictionary<string, ModuleSetting>
    {
        ["grant"] = new("Manifest:Grant", "boolean", "Install the manifest-validator grant", DefaultValue: "false")
    };

    public void Configure(IServiceCollection services, Catalog catalog, string stateDirectory, IConfiguration config)
    {
        if (grant || config.GetValue<bool>("Manifest:Grant"))
            catalog.AddResource(new Resource("validator", "artifact-manifest", 1, "v1", "Validate artifact manifests"));
    }

    public void RegisterActivities(Elsa.Features.Services.IModule elsa)
    {
        if (unsupportedAttribute) elsa.AddAuthorableActivity<CheckLabel>();
        if (unsupported) elsa.AddAuthorableActivity<UnsupportedDate>();
        elsa.AddAuthorableActivity<PositiveCount>();
        elsa.AddAuthorableActivity<CooperativeDelay>();
        elsa.AddAuthorableActivity<SettlingDelay>();
        elsa.AddAuthorableActivity<UnexpectedFault>();
        elsa.AddAuthorableActivity<CountFindings>();
        elsa.AddAuthorableActivity<CheckManifest>("validator", "artifact-manifest");
    }
}
