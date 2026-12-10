using Xin.Agent.Core;
using Xin.Agent.Persistence.Sqlite;
using System.Text.Json;

namespace Xin.Agent.Hosting;

public static class Replay
{
    public static async Task Stream(HttpContext ctx, string id, long? afterSequence, RunStore db, Catalog catalog)
    {
        var owner = Protocol.Owner(ctx);
        var cursor = afterSequence ?? 0;
        if (cursor < 0) throw new ApiError(422, "invalid_cursor");
        var page = db.Events(owner, id, cursor);
        ctx.Response.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-store";
        await ctx.Response.StartAsync(ctx.RequestAborted);
        ExecutionPreviews.Preview? prior = null;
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
                var preview = catalog.Previews.Read(id);
                if (preview != null && preview != prior)
                {
                    using var send = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                    send.CancelAfter(TimeSpan.FromSeconds(5));
                    var data = JsonSerializer.Serialize(new { runId = id, type = preview.Kind, text = preview.Text });
                    await ctx.Response.WriteAsync($"event: preview\ndata: {data}\n\n", send.Token);
                    await ctx.Response.Body.FlushAsync(send.Token);
                }
                prior = preview;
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
