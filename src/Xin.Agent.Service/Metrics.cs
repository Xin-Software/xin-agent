using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;

namespace Xin.Agent.Service;

public sealed record Metric(string Name, double Value, long Sequence);

public sealed partial class RunStore
{
    public Metric RecordMetric(string owner, string run, string name, double value) => Write(() =>
    {
        Get(owner, run);
        if (name.Length is 0 or > 48 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') || !double.IsFinite(value))
            throw new ApiError(422, "invalid_metric");
        if (Convert.ToInt64(Scalar("SELECT count(*) FROM metrics WHERE run=$0", run)) >= 32)
            throw new ApiError(429, "metric_limit");
        Append(run, "metric.recorded", new { name, value });
        var seq = Convert.ToInt64(Scalar("SELECT MAX(seq) FROM journal WHERE run=$0", run));
        Exec("INSERT INTO metrics VALUES($0,$1,$2,$3)", run, name, value, seq);
        return new Metric(name, value, seq);
    });

    public List<Metric> Metrics(string owner, string run)
    {
        lock (sync)
        {
            Get(owner, run);
            return Rows("SELECT name,value,seq FROM metrics WHERE run=$0 ORDER BY seq LIMIT 32",
                r => new Metric(r.GetString(0), r.GetDouble(1), r.GetInt64(2)), run);
        }
    }

    public object Inspect(string run, string section)
    {
        lock (sync)
        {
            var owner = Scalar("SELECT owner FROM runs WHERE id=$0", run) as string ?? throw new ApiError(404, "unknown_run");
            var snapshot = Snapshot(run);
            object records = section switch
            {
                "trace" => Events(owner, run, Math.Max(0, snapshot.AsOfSequence - 16), false),
                "tools" => Events(owner, run, 0, false, "tool.completed"),
                "metrics" => Metrics(owner, run),
                "usage" => snapshot.Usage,
                "budget" => snapshot.RemainingCalls,
                "history" => History(owner, Get(owner, run).Workflow, 8),
                _ => throw new ApiError(422, "unknown_evidence_section")
            };
            return new { snapshot.AsOfSequence, snapshot.Incomplete, section, records };
        }
    }
}

[Activity("Xin")]
public sealed class Inspect : CodeActivity
{
    [Input] public Input<string> Section { get; set; } = default!;
    protected override void Execute(ActivityExecutionContext context)
    {
        var result = context.GetRequiredService<RunStore>().Inspect(context.RootRun(), Section.Get(context)!);
        context.WorkflowExecutionContext.Output["result"] = JsonSerializer.Serialize(result, JsonSerializerOptions.Web);
    }
}
