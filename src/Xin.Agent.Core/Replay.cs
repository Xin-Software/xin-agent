using System.Text.Json;

namespace Xin.Agent.Service;

public sealed class ReplayGap(long earliest) : ApiError(409, "cursor_expired")
{
    public long EarliestSequence { get; } = earliest;
}

public sealed record TraceFilter(string? Workflow, string? WorkflowVersion, string? From, string? Until, string? ResourceId, string? Outcome)
{
    public static TraceFilter Parse(Func<string, string?> read)
    {
        string? Text(string key)
        {
            var value = read(key);
            if (value?.Length > 128) throw new ApiError(422, "invalid_trace_filter");
            return value;
        }
        string? Timestamp(string key)
        {
            var value = Text(key);
            if (value == null) return null;
            if (!DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var stamp))
                throw new ApiError(422, "invalid_time_range");
            return stamp.ToUniversalTime().ToString("O");
        }
        var from = Timestamp("from");
        var until = Timestamp("until");
        if (from != null && until != null && string.CompareOrdinal(from, until) > 0) throw new ApiError(422, "invalid_time_range");
        return new(Text("workflow"), Text("workflowVersion"), from, until, Text("resourceId"), Text("outcome"));
    }
}
