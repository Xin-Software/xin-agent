using System.Text.Json;

namespace Xin.Agent.Core;

public sealed record Metric(string Name, double Value, long Sequence);
