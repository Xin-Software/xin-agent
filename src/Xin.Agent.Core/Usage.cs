namespace Xin.Agent.Service;

public sealed record Usage(long Calls, long ReservedInput, long ReservedOutput, long ReportedInput, long ReportedOutput, long Unsettled, long ReportedCachedInput, long ReportedReasoning);
