using System.Text.Json;

namespace Xin.Agent.Core;

public sealed record Evidence(long RecordRevision, bool Incomplete, Usage Usage, long RemainingCalls, long ToolFailures);
public sealed record Annotation(long Sequence, string Actor, string Note);
