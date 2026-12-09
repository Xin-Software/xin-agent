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

public static class Replay
{
    public static async Task Stream(HttpContext ctx, string id, long? afterSequence, RunStore db)
    {
        var owner = Protocol.Owner(ctx);
        var cursor = afterSequence ?? 0;
        if (cursor < 0) throw new ApiError(422, "invalid_cursor");
        var page = db.Events(owner, id, cursor);
        ctx.Response.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-store";
        await ctx.Response.StartAsync(ctx.RequestAborted);
        try
        {
            while (!ctx.RequestAborted.IsCancellationRequested)
            {
                foreach (var item in page)
                {
                    using var send = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                    send.CancelAfter(TimeSpan.FromSeconds(5));
                    await ctx.Response.WriteAsync($"id: {item.Sequence}\ndata: {JsonSerializer.Serialize(item, JsonSerializerOptions.Web)}\n\n", send.Token);
                    await ctx.Response.Body.FlushAsync(send.Token);
                    cursor = item.Sequence;
                    if (item.Type is "execution.completed" or "execution.failed" or "execution.cancelled" or "execution.interrupted" or "execution.uncertain") return;
                }
                if (page.Count == 0 && db.Get(owner, id).State is ("completed" or "failed" or "cancelled" or "uncertain" or "interrupted"))
                {
                    // Recheck the journal after reading state so a concurrent terminal transition is delivered.
                    page = db.Events(owner, id, cursor);
                    if (page.Count == 0) return;
                    continue;
                }
                await Task.Delay(150, ctx.RequestAborted);
                page = db.Events(owner, id, cursor);
            }
        }
        catch (ReplayGap gap)
        {
            await ctx.Response.WriteAsync($"event: gap\ndata: {{\"earliestSequence\":{gap.EarliestSequence}}}\n\n", ctx.RequestAborted);
        }
        catch (OperationCanceledException) { }
    }
}
