using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Xin.Agent.Service;

public static class Observability
{
    public const string Name = "Xin.Agent";
    public static readonly ActivitySource Source = new(Name);
    public static readonly Meter Meter = new(Name);
    public static readonly Counter<long> Transitions = Meter.CreateCounter<long>("xin.run.transitions");
    public static readonly Histogram<double> Durations = Meter.CreateHistogram<double>("xin.activity.duration", "ms");
}
