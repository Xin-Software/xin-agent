using System.Text.Json;

namespace Xin.Agent.Service;

public sealed record Evidence(long AsOfSequence, bool Incomplete, Usage Usage, long RemainingCalls, long ToolFailures);
public sealed record Annotation(long Sequence, string Actor, string Note);
