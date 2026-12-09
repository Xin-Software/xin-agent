namespace Xin.Agent.Core;

public sealed record Usage(long Calls, long ReservedInput, long ReservedOutput, long ReportedInput, long ReportedOutput, long Unsettled, long ReportedCachedInput, long ReportedReasoning);
