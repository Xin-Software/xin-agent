using Xin.Agent.Core;
using Xin.Agent.Workflows;
using Xin.Agent.Tools;
using Xin.Agent.Persistence.Sqlite;
using System.Net.WebSockets;
using System.Text.Json;

namespace Xin.Agent.Hosting;

public static class Protocol
{
    public static ExecutionPrincipal Principal(HttpContext ctx) => (ExecutionPrincipal)ctx.Items[typeof(ExecutionPrincipal)]!;
    public static string Owner(HttpContext ctx) => Principal(ctx).Subject;
    public static string? DecisionScope(HttpContext ctx) => Principal(ctx).IsOperator ? null : Owner(ctx);
    public static object Workflows(Catalog catalog) => catalog.Builtins.Where(x => catalog.ShowExamples && !catalog.Active.ContainsKey(x.Key)).Concat(catalog.Active.ToArray()).Select(x => new { name = x.Key, version = x.Value, entry = catalog.Entry(x.Value) }).ToArray();
    public static object Capabilities(Catalog catalog, bool registration = false) => new
    {
        protocolVersion = 1,
        workflows = Workflows(catalog),
        features = new[] { "workflow-authoring", "durable-admission", "sessions", "execution-replay", "sse", "confirmation", "choice", "structured-input", "trace", "annotations", "execution-topology", "model-prompts", "tool-artifacts", "registered-tools", "assistant-previews", "value-schemas-v1", "per-tool-workflow-bindings" }.Concat(registration ? new[] { "tool-registration" } : []).Concat(catalog.Resources.Any(r => r.Type == "workspace") ? new[] { "session-workspaces" } : []),
        maxReplayPage = 64,
        maxSubscriptions = 4
    };

    internal static Task<object> DiscoverModels(HttpContext ctx, Catalog catalog, string provider, bool refresh)
    {
        if (!catalog.Discover(Owner(ctx)).Any(r => r.Type == "provider" && r.Id == provider))
            throw new ApiError(404, "unknown_provider_connection");
        return (ctx.RequestServices.GetService<IModelDiscovery>() ?? throw new ApiError(404, "discovery_unavailable")).List(provider, refresh, ctx.RequestAborted);
    }

    public static RunSession CreateSession(ISessionStore db, string owner, JsonElement p, string? fallback)
    {
        Fields.Object(p, "workflow", "workspaceId");
        var workflow = Fields.Text(p, "workflow", 128) ?? db.Default(owner) ?? fallback ?? throw new ApiError(422, "workflow_required");
        return db.CreateSession(owner, workflow, workspaceId: Fields.Text(p, "workspaceId", 64));
    }

    public static Decision Interaction(RunStore db, string? owner, string id) =>
        db.Interactions(owner, id).SingleOrDefault() ?? throw new ApiError(404, "unknown_interaction");

    public static Decision Respond(RunStore db, string id, JsonElement p, string actor, bool human)
    {
        var scope = human ? null : actor;
        var decision = Interaction(db, scope, id);
        if (decision.Authority == "operator" && !human) throw new ApiError(403, "operator_required");
        Fields.Object(p, "interactionId", "expectedRevision", "response", "idempotencyKey");
        if (Fields.Text(p, "interactionId", 64) is { } bodyId && bodyId != id)
            throw new ApiError(422, "id_mismatch");
        string response;
        if (decision.ResponseSchema != null)
        {
            if (!p.TryGetProperty("response", out var answer)) throw new ApiError(422, "response_required");
            response = answer.GetRawText();
        }
        else if (decision.Kind == "structured")
        {
            if (!p.TryGetProperty("response", out var value)) throw new ApiError(422, "invalid_response");
            Fields.Object(value, "answer");
            var answer = Fields.Text(value, "answer", 2048) ?? throw new ApiError(422, "answer_required");
            response = JsonSerializer.Serialize(new { answer });
        }
        else response = Fields.Text(p, "response", 2048) ?? throw new ApiError(422, "response_required");
        return db.Respond(scope, actor, id, response,
            Fields.Number(p, "expectedRevision", -1), Fields.Key(Fields.Text(p, "idempotencyKey", 128)));
    }

    public static async Task Socket(HttpContext ctx, RunStore db, string? fallback)
    {
        if (!ctx.WebSockets.IsWebSocketRequest || ctx.Request.Headers.ContainsKey("Origin"))
            throw new ApiError(400, "native_websocket_required");
        using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        var subscriptions = new Dictionary<string, long>();
        var previews = new Dictionary<string, ExecutionPreviews.Preview?>();
        var owner = Owner(ctx);
        var human = Principal(ctx).IsOperator;
        var registration = ctx.RequestServices.GetService<ToolRegistration>();
        var messageLimit = human && registration != null ? 112 * 1024 : 65536;
        var initialized = false;
        var receive = Receive(socket, messageLimit, lifetime.Token);
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                if (subscriptions.Count > 0)
                    await Task.WhenAny(receive, Task.Delay(150, lifetime.Token));
                if (receive.IsCompleted || subscriptions.Count == 0)
                {
                    var bytes = await receive;
                    if (bytes == null) break;
                    JsonElement? id = null;
                    object message;
                    try
                    {
                        using var document = JsonDocument.Parse(bytes);
                        var request = document.RootElement;
                        if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty("id", out var identifier) ||
                            identifier.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
                            throw new RpcError(-32600, "invalid_request");
                        id = identifier.Clone();
                        if (!request.TryGetProperty("jsonrpc", out var version) || !version.ValueEquals("2.0") ||
                            !request.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String)
                            throw new RpcError(-32600, "invalid_request");
                        var p = request.TryGetProperty("params", out var parameters) ? parameters : Empty;
                        if (p.ValueKind != JsonValueKind.Object) throw new RpcError(-32602, "invalid_params");
                        if (method.GetString() != "initialize" && !initialized) throw new RpcError(-32001, "initialize_required");
                        if (bytes.Length > 65536 && !method.ValueEquals("tool/register")) throw new RpcError(-32600, "request_too_large");
                        var result = await Dispatch(method.GetString()!, p);
                        message = new { jsonrpc = "2.0", id, result };
                    }
                    catch (JsonException) { message = Error(id, -32700, "parse_error"); }
                    catch (InvalidOperationException) { message = Error(id, -32600, "invalid_request"); }
                    catch (RpcError error) { message = Error(id, error.Code, error.Message); }
                    catch (ReplayGap gap) { message = new { jsonrpc = "2.0", id, error = new { code = -32009, message = gap.Message, data = new { gap.EarliestSequence } } }; }
                    catch (Microsoft.Data.Sqlite.SqliteException error) when (error.SqliteErrorCode == 13) { message = Error(id, -32000, "storage_full"); }
                    catch (ApiError error) { message = Error(id, error.Status == 422 ? -32602 : -32000, error.Message); }
                    await Send(socket, message, lifetime.Token);
                    receive = Receive(socket, messageLimit, lifetime.Token);
                }
                foreach (var runId in subscriptions.Keys.ToArray())
                {
                    List<JournalEvent> page;
                    try { page = db.Events(owner, runId, subscriptions[runId]); }
                    catch (ReplayGap gap)
                    {
                        await Send(socket, new { jsonrpc = "2.0", method = "execution/gap", @params = new { runId, gap.EarliestSequence } }, lifetime.Token);
                        subscriptions.Remove(runId);
                        previews.Remove(runId);
                        continue;
                    }
                    foreach (var item in page)
                    {
                        await Send(socket, new { jsonrpc = "2.0", method = "execution/event", @params = item }, lifetime.Token);
                        subscriptions[runId] = item.Sequence;
                    }
                    if (previews.TryGetValue(runId, out var prior) && db.Catalog.Previews.Read(runId) is { } preview && prior != preview)
                    {
                        await Send(socket, new { jsonrpc = "2.0", method = "execution/preview", @params = new { runId, type = preview.Kind, text = preview.Text } }, lifetime.Token);
                        previews[runId] = preview;
                    }
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or IOException) { }
        finally
        {
            await lifetime.CancelAsync();
            try { await receive; } catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException) { }
            if (socket.State == WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        }

        async Task<object?> Dispatch(string method, JsonElement p)
        {
            if (method.StartsWith("workflow/manage/", StringComparison.Ordinal))
            {
                if (!human) throw new ApiError(403, "operator_required");
                return await ctx.RequestServices.GetRequiredService<WorkflowLibrary>().Manage(method[16..], p, owner);
            }
            switch (method)
            {
                case "initialize":
                    Fields.Object(p, "protocolVersion");
                    if (Fields.Number(p, "protocolVersion", 1) != 1) throw new ApiError(422, "unsupported_version");
                    break;
                case "tool/list":
                case "resource/list":
                case "workflow/list":
                case "run/list":
                    Fields.Object(p);
                    break;
                case "session/list": Fields.Object(p, "archived"); break;
                case "session/rename": Fields.Object(p, "sessionId", "title"); break;
                case "session/archive": Fields.Object(p, "sessionId", "archived"); break;
                case "usage/get": Fields.Object(p, "runId", "inclusive"); break;
                case "execution/artifact": Fields.Object(p, "runId", "artifactId", "offset"); break;
                case "execution/artifacts":
                case "execution/model-calls": Fields.Object(p, "runId"); break;
                case "execution/model-prompt": Fields.Object(p, "runId", "attemptId"); break;
                case "execution/topology":
                case "execution/children":
                case "execution/blocks":
                case "run/get":
                case "run/cancel":
                case "execution/metrics":
                case "execution/unsubscribe":
                case "interaction/list":
                    Fields.Object(p, "runId"); break;
                case "session/transcript":
                case "session/get": Fields.Object(p, "sessionId"); break;
                case "interaction/get": Fields.Object(p, "interactionId"); break;
                case "execution/replay":
                    Fields.Object(p, "runId", "afterSequence"); break;
                case "execution/subscribe": Fields.Object(p, "runId", "afterSequence", "previews"); break;
                case "execution/trace": Fields.Object(p, "runId", "afterSequence", "eventType", "activityId", "workflow", "workflowVersion", "from", "until", "resourceId", "outcome"); break;
                case "execution/annotate": Fields.Object(p, "runId", "note"); break;
                case "execution/list": return db.Executions(owner, Fields.Text(p, "after", 128), (int)Fields.Number(p, "limit", 50), Fields.Text(p, "workflow", 128), Fields.Text(p, "status", 32));
                case "execution/detail": return db.Execution(owner, Id("executionId"));
                case "execution/occurrences": return db.Occurrences(owner, Id("executionId"), Fields.Text(p, "after", 128), (int)Fields.Number(p, "limit", 50));
                case "execution/occurrence": return db.Occurrence(owner, Id("executionId"), Id("occurrenceId"));
                case "execution/value-evidence": return db.EvidenceValue(owner, Id("executionId"), Id("occurrenceId"), Id("direction"), Id("portId"));
                case "execution/models": return db.ModelInvocations(owner, Id("executionId"), Fields.Text(p, "after", 128), (int)Fields.Number(p, "limit", 50));
                case "execution/tools": return db.ToolInvocations(owner, Id("executionId"), Fields.Text(p, "after", 128), (int)Fields.Number(p, "limit", 50));
                case "execution/history": Fields.Object(p, "workflow", "limit"); break;
            }
            static bool Boolean(JsonElement value) => value.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => throw new ApiError(422, "expected_boolean") };
            string Id(string name) => Fields.Text(p, name, 64) ?? throw new ApiError(422, "missing_id");
            var cursor = Fields.Number(p, "afterSequence", 0);
            switch (method)
            {
                case "initialize":
                    initialized = true;
                    return Capabilities(db.Catalog, registration != null);
                case "type/dependencies":
                    if (!human) throw new ApiError(403, "operator_required");
                    Fields.Object(p, "id");
                    var typeId = Id("id");
                    if (!WorkflowDesign.Identifier(typeId)) throw new ApiError(422, "invalid_type_id");
                    return ctx.RequestServices.GetRequiredService<TypeAdministration>().References(typeId);
                case "type/list": Fields.Object(p); return db.Catalog.Types;
                case "type/register" or "type/validate" or "type/retire":
                    return ctx.RequestServices.GetRequiredService<TypeAdministration>().Manage(method[5..], p, human);
                case "tool/register":
                    if (!human) throw new ApiError(403, "operator_required");
                    return (registration ?? throw new RpcError(-32601, "method_not_found")).Register(p);
                case "models/list":
                    Fields.Object(p, "provider");
                    return await DiscoverModels(ctx, db.Catalog, Id("provider"), false);
                case "resource/list": return db.Catalog.Discover(owner);
                case "tool/list": return db.Catalog.DiscoverTools(owner);
                case "execution/history":
                    var limit = Fields.Number(p, "limit", 16);
                    if (limit > 32) throw new ApiError(422, "history_limit");
                    return db.History(owner, Id("workflow"), (int)limit);
                case "execution/trace": return db.Events(owner, Id("runId"), cursor, replay: false, eventType: Fields.Text(p, "eventType", 96), activity: Fields.Text(p, "activityId", 64), filter: TraceFilter.Parse(name => Fields.Text(p, name, 128)));
                case "execution/metrics":
                    var current = db.Get(owner, Id("runId"));
                    return db.Snapshot(current.RunId);
                case "execution/annotate": return db.Annotate(owner, Id("runId"), Fields.Text(p, "note", 512) ?? throw new ApiError(422, "missing_note"));
                case "workflow/list": return Workflows(db.Catalog);
                case "workflow/default":
                    Fields.Object(p, "workflow");
                    return new { workflow = db.SetDefault(owner, Fields.Text(p, "workflow", 128)) };
                case "session/start":
                    if (fallback == null && db.Default(owner) == null && !p.TryGetProperty("workflow", out _))
                        return new { selectionRequired = true, workflows = Workflows(db.Catalog) };
                    return CreateSession(db, owner, p, fallback);
                case "session/attach":
                    Fields.Object(p, "sessionId", "name", "text");
                    var files = ctx.RequestServices.GetService<LocalTools>() ?? throw new ApiError(403, "workspace_unavailable");
                    return await files.AttachAsync(db.Session(owner, Id("sessionId")), p, lifetime.Token);
                case "session/transcript": return db.Transcript(owner, Id("sessionId"));
                case "session/list": return db.Sessions(owner, p.TryGetProperty("archived", out var flag) && Boolean(flag));
                case "session/rename": return db.LabelSession(owner, Id("sessionId"), Fields.Text(p, "title", 96) ?? throw new ApiError(422, "missing_title"), null);
                case "session/archive": return db.LabelSession(owner, Id("sessionId"), null, p.TryGetProperty("archived", out var archive) ? Boolean(archive) : throw new ApiError(422, "missing_archived"));
                case "session/get": return db.Session(owner, Id("sessionId"));
                case "run/authorize-entry":
                    if (!human) throw new ApiError(403, "operator_required");
                    var runnerSubject = ctx.RequestServices.GetRequiredService<LocalPrincipals>().Runner.Subject;
                    var admission = Submission.Parse(p, null, fallback, db, runnerSubject, true);
                    if (db.Catalog.DesignFor(admission.Version)?.Entry.Kind != "Confirmation") throw new ApiError(422, "confirmation_required");
                    return db.Admit(runnerSubject, admission);
                case "run/submit":
                    try { return db.Admit(owner, Submission.Parse(p, null, fallback, db, owner, human)); }
                    catch (ApiError e) when (e.Message == "workflow_required" ||
                        e.Message == "invalid_idempotency_key" && fallback == null && db.Default(owner) == null &&
                        !p.TryGetProperty("sessionId", out _) && !p.TryGetProperty("workflow", out _))
                    { return new { selectionRequired = true, workflows = Workflows(db.Catalog) }; }
                case "run/list": return db.List(owner);
                case "execution/topology":
                    var pinned = db.Get(owner, Id("runId"));
                    var design = db.Catalog.DesignFor(pinned.WorkflowVersion);
                    return new
                    {
                        pinned.WorkflowVersion,
                        design = design == null ? null : new
                        {
                            design.Start,
                            rows = design.Rows.Select(row => new
                            {
                                row.Id,
                                row.Kind,
                                row.Title,
                                routes = row.Routes.Select(route => new { route.Id, route.Label, route.To })
                            })
                        }
                    };
                case "execution/model-calls": return db.ModelCalls(owner, Id("runId"));
                case "execution/artifacts": return db.ToolArtifacts(owner, Id("runId"));
                case "execution/artifact": return db.ToolArtifact(owner, Id("runId"), Id("artifactId"), Fields.Number(p, "offset", 0));
                case "execution/model-prompt": return db.ModelPrompt(owner, Id("runId"), Id("attemptId"));
                case "execution/blocks": return db.Visits(owner, Id("runId"));
                case "execution/children": return db.Children(owner, Id("runId"));
                case "usage/get": return db.GetUsage(owner, Id("runId"), !p.TryGetProperty("inclusive", out var inclusive) || inclusive.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => throw new ApiError(422, "invalid_inclusive") });
                case "run/get": return db.Get(owner, Id("runId"));
                case "run/cancel": return db.Cancel(owner, Id("runId"));
                case "execution/replay": return db.Events(owner, Id("runId"), cursor);
                case "execution/subscribe":
                    var run = db.Get(owner, Id("runId"));
                    if (!subscriptions.ContainsKey(run.RunId) && subscriptions.Count >= 4) throw new ApiError(429, "subscription_capacity");
                    db.Events(owner, run.RunId, cursor);
                    if (p.TryGetProperty("previews", out var enabled))
                    {
                        if (enabled.ValueKind == JsonValueKind.True) previews[run.RunId] = null;
                        else if (enabled.ValueKind != JsonValueKind.False) throw new ApiError(422, "invalid_previews");
                        else previews.Remove(run.RunId);
                    }
                    else previews.Remove(run.RunId);
                    subscriptions[run.RunId] = cursor;
                    return new { subscribed = true };
                case "execution/unsubscribe": previews.Remove(Id("runId")); return new { removed = subscriptions.Remove(Id("runId")) };
                case "interaction/list": return db.Interactions(DecisionScope(ctx), run: Fields.Text(p, "runId", 64));
                case "interaction/get": return Interaction(db, DecisionScope(ctx), Id("interactionId"));
                case "interaction/respond": return Respond(db, Id("interactionId"), p, owner, human);
                case "run/input": throw new ApiError(409, "unsupported_checkpoint");
                default: throw new RpcError(-32601, "method_not_found");
            }
        }
    }

    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });
    private sealed class RpcError(int code, string message) : Exception(message) { public int Code => code; }
    private static object Error(JsonElement? id, int code, string message) => new { jsonrpc = "2.0", id, error = new { code, message } };

    private static async Task<byte[]?> Receive(WebSocket socket, int limit, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        using var stream = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(), deadline.Token);
            if (part.MessageType == WebSocketMessageType.Close) return null;
            if (part.MessageType != WebSocketMessageType.Text || stream.Length + part.Count > limit)
                throw new IOException("Unsupported message type or size");
            stream.Write(buffer, 0, part.Count);
            if (part.EndOfMessage) return stream.ToArray();
        }
    }

    private static async Task Send(WebSocket socket, object value, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web).AsMemory(),
            WebSocketMessageType.Text, true, deadline.Token);
    }
}
