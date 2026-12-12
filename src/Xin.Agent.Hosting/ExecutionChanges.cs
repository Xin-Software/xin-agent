using Xin.Agent.Core;
using Xin.Agent.Persistence.Sqlite;
using System.Text.Json;

namespace Xin.Agent.Hosting;

// Invalidations, not replay. Every connection starts with current committed state.
public static class ExecutionChanges
{
    public static async Task Stream(HttpContext ctx, string id, RunStore db, Catalog catalog)
    {
        var owner = Protocol.Owner(ctx);
        db.Get(owner, id);
        ctx.Response.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-store";
        await ctx.Response.StartAsync(ctx.RequestAborted);
        long? revision = null;
        ExecutionPreviews.Preview? prior = null;
        try
        {
            while (!ctx.RequestAborted.IsCancellationRequested)
            {
                var change = db.RecordChange(owner, id);
                if (revision != change.Revision)
                {
                    await Send("records", change);
                    revision = change.Revision;
                }
                var preview = catalog.Previews.Read(id);
                if (preview != null && preview != prior)
                    await Send("preview", new { executionId = id, kind = preview.Kind, text = preview.Text, provisional = true });
                prior = preview;
                await Task.Delay(150, ctx.RequestAborted);
            }
        }
        catch (OperationCanceledException) { }
        async Task Send(string kind, object value)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            await ctx.Response.WriteAsync($"event: {kind}\ndata: {JsonSerializer.Serialize(value, JsonSerializerOptions.Web)}\n\n", deadline.Token);
            await ctx.Response.Body.FlushAsync(deadline.Token);
        }
    }
}
