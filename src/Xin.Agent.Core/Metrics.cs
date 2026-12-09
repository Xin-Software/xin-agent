using System.Text.Json;

namespace Xin.Agent.Service;

public sealed record Metric(string Name, double Value, long Sequence);
