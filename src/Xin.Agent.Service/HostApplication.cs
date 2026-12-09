using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using OpenTelemetry.Resources;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Persistence.EFCore.Extensions;
using Elsa.Persistence.EFCore.Modules.Management;
using Elsa.Persistence.EFCore.Modules.Runtime;
using Microsoft.Data.Sqlite;
using Elsa.Features.Services;

namespace Xin.Agent.Service;

public static class HostApplication
{
    public static async Task RunAsync(string[] args, Action<IModule>? configure = null)
    {

        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Xin Agent requires Linux");
        var builder = WebApplication.CreateBuilder(args);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddFilter("Elsa.Workflows.Middleware.Activities.ExceptionHandlingMiddleware", LogLevel.None);
        ProtectedValues.Register(Environment.GetEnvironmentVariable("OPENAI_API_KEY"));
        var runner = Secret("XIN_RUNNER_TOKEN");
        var human = Secret("XIN_OPERATOR_TOKEN");
        if (CryptographicOperations.FixedTimeEquals(runner, human))
            throw new InvalidOperationException("Configure distinct runner and operator credentials");
        var directory = Path.GetFullPath(Environment.GetEnvironmentVariable("XIN_STATE") ?? "xin-state");
        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if ((File.GetUnixFileMode(directory) & (UnixFileMode)63) != 0)
            throw new InvalidOperationException("The state directory must be private (0700)");
        using var writer = new FileStream(Path.Combine(directory, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "elsa.db") }.ToString();
        foreach (var gate in new[] { "choice", "text", "structured" }) Catalog.Register(gate, $"xin-{gate}-v1");
        var commandsPath = Environment.GetEnvironmentVariable("XIN_COMMANDS");
        bool workspace = Environment.GetEnvironmentVariable("XIN_WORKSPACE_TOOLS") switch
        {
            "read" => true,
            null => commandsPath != null,
            _ => throw new InvalidDataException("XIN_WORKSPACE_TOOLS accepts read")
        };
        if (workspace)
        {
            builder.Services.AddSingleton(new LocalTools(commandsPath, directory));
            if (Catalog.Supports("agent")) Catalog.Register("workspace-agent", "xin-workspace-agent-v1");
            if (commandsPath != null) Catalog.Register("local", "xin-local-v1");
        }
        var externalPath = Environment.GetEnvironmentVariable("XIN_EXTERNAL_CONTRACT");
        string? endpointRevision = null;
        if (externalPath != null)
        {
            var endpoint = new Delegation(externalPath);
            endpointRevision = endpoint.Revision;
            builder.Services.AddSingleton(endpoint);
            Catalog.Register("delegate", "xin-delegate-v1");
        }
        var eventSecret = Environment.GetEnvironmentVariable("XIN_EVENT_SECRET");
        var source = Environment.GetEnvironmentVariable("XIN_EVENT_SOURCE") ?? "configured-source";
        EventIngress? ingress = null;
        var apiToken = Environment.GetEnvironmentVariable("XIN_EVENT_TOKEN");
        var previous = Environment.GetEnvironmentVariable("XIN_PREVIOUS_EVENT_SECRET");
        if (previous != null && eventSecret == null) throw new InvalidDataException("Previous event secret requires a current signing key");
        if (eventSecret != null || apiToken != null)
        {
            if (source.Length is 0 or > 64 || !source.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                throw new InvalidDataException("Invalid event source");
            var hashes = new List<byte[]> { human, runner };
            byte[]? tokenHash = null;
            foreach (var name in new[] { "XIN_EVENT_TOKEN", "XIN_EVENT_SECRET", "XIN_PREVIOUS_EVENT_SECRET" })
            {
                if (Environment.GetEnvironmentVariable(name) == null) continue;
                var hash = Secret(name);
                if (hashes.Any(other => CryptographicOperations.FixedTimeEquals(hash, other)))
                    throw new InvalidDataException("Configure distinct source and user credentials");
                hashes.Add(hash);
                if (name == "XIN_EVENT_TOKEN") tokenHash = hash;
            }
            ingress = new EventIngress(source, new[] { eventSecret, previous }.OfType<string>().ToArray(), tokenHash);
            Catalog.Register("wait-event", "xin-wait-event-v1");
        }
        var skills = new Skills(Environment.GetEnvironmentVariable("XIN_SKILLS"));
        builder.Services.AddSingleton(skills);
        builder.Services.AddSingleton(new Profiles(Environment.GetEnvironmentVariable("XIN_PROFILES"), skills));
        if (endpointRevision != null) Catalog.AddResource(new Resource("endpoint", "delegation", 1, endpointRevision, "Configured task service"));
        if (ingress != null) Catalog.AddResource(new Resource("event-subscription", source, 1, "v1", "Signed external event source"));
        if (skills.Metadata.Any()) Catalog.Register("skill", "xin-skill-v1");
        var limits = ExecutionLimits.Load(Environment.GetEnvironmentVariable("XIN_LIMITS"));
        var policyDigest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(limits)));
        Catalog.AddResource(new Resource("execution-policy", "default", 1, policyDigest, "Run-level resource limits"));
        Catalog.SealPolicy(skills.Metadata, endpointRevision, limits);
        var workflows = Environment.GetEnvironmentVariable("XIN_WORKFLOWS");
        Catalog.ShowExamples = Environment.GetEnvironmentVariable("XIN_EXAMPLE_WORKFLOWS") == "1";
        builder.Services.AddSingleton(new WorkflowDirectory(Path.GetFullPath(workflows ?? Path.Combine(directory, "workflows"))));
        builder.Services.AddSingleton<WorkflowLibrary>();
        var fallback = Environment.GetEnvironmentVariable("XIN_DEFAULT_WORKFLOW");

        builder.WebHost.UseUrls($"http://127.0.0.1:{int.Parse(Environment.GetEnvironmentVariable("XIN_PORT") ?? "7331")}");
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = 65536;
            k.Limits.MaxConcurrentConnections = 64;
            k.Limits.MaxConcurrentUpgradedConnections = 32;
        });
        var telemetry = builder.Services.AddOpenTelemetry().ConfigureResource(r => r.AddService("xin-agent"));
        var export = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT") != null;
        telemetry.WithTracing(t => { t.AddSource(Observability.Name); if (export) t.AddOtlpExporter(); });
        telemetry.WithMetrics(m => { m.AddMeter(Observability.Name); if (export) m.AddOtlpExporter(); });
        builder.Services.AddSingleton<Elsa.Workflows.IActivityExecutionPipelineContributor, ActivityEvidence>();
        builder.Services.AddElsa(elsa =>
        {
            configure?.Invoke(elsa);
            elsa.AddActivity<Echo>();
            elsa.AddActivity<WorkflowBlock>();
            elsa.AddActivity<Inspect>();
            elsa.AddActivity<InvokePinned>();
            elsa.AddActivity<BudgetAvailable>();
            elsa.AddActivity<ReadEvidence>();
            if (commandsPath != null) elsa.AddActivity<LocalTool>();
            if (externalPath != null) elsa.AddActivity<StartDelegation>();
            elsa.AddActivity<ReadSkill>();
            elsa.UseWorkflowManagement(m => m.UseEntityFrameworkCore(s => s.UseSqlite(connection)));
            elsa.UseWorkflowRuntime(m => m.UseEntityFrameworkCore(s => s.UseSqlite(connection)));
        });
        var databaseMiB = int.Parse(Environment.GetEnvironmentVariable("XIN_DATABASE_MIB") ?? "512");
        builder.Services.AddSingleton(_ => new RunStore(Path.Combine(directory, "xin.db"), limits, databaseMiB));
        builder.Services.AddSingleton<Execution>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Execution>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<WorkflowLibrary>());
        var app = builder.Build();

        app.UseWebSockets();
        app.Use(async (ctx, next) =>
        {
            try
            {
                if (!ctx.Request.Path.StartsWithSegments("/health") && ctx.Request.Path != "/v1/events")
                {
                    var header = ctx.Request.Headers.Authorization.ToString();
                    if (!header.StartsWith("Bearer ", StringComparison.Ordinal)) throw new ApiError(401, "unauthorized");
                    var hash = SHA256.HashData(Encoding.UTF8.GetBytes(header[7..]));
                    var isHuman = CryptographicOperations.FixedTimeEquals(hash, human);
                    if (!(CryptographicOperations.FixedTimeEquals(hash, runner) | isHuman)) throw new ApiError(401, "unauthorized");
                    ctx.Items["operator"] = isHuman;
                    if (!ctx.RequestServices.GetRequiredService<Execution>().Ready) throw new ApiError(503, "starting");
                }
                await next();
            }
            catch (ReplayGap gap) when (!ctx.Response.HasStarted)
            {
                ctx.Response.StatusCode = 409;
                await ctx.Response.WriteAsJsonAsync(new { error = gap.Message, gap.EarliestSequence });
            }
            catch (ApiError error) when (!ctx.Response.HasStarted)
            {
                ctx.Response.StatusCode = error.Status;
                await ctx.Response.WriteAsJsonAsync(new { error = error.Message });
            }
            catch (SqliteException error) when (error.SqliteErrorCode == 13 && !ctx.Response.HasStarted)
            {
                ctx.Response.StatusCode = 507;
                await ctx.Response.WriteAsJsonAsync(new { error = "storage_full" });
            }
            catch (JsonException) when (!ctx.Response.HasStarted)
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsJsonAsync(new { error = "invalid_json" });
            }
        });
        if (externalPath != null) app.MapPost("/v1/runs/{id}/external/cancel", (HttpContext ctx, RunStore db, Delegation endpoint, string id) => endpoint.Cancel(ctx, db, id));
        if (externalPath != null) app.MapPost("/v1/runs/{id}/external/input", (HttpContext ctx, RunStore db, Delegation endpoint, string id) => endpoint.Respond(ctx, db, id));
        if (ingress != null) app.MapPost("/v1/events", (HttpContext ctx, RunStore db, Execution execution) =>
            execution.Ready ? ingress.Receive(ctx, db) : throw new ApiError(503, "starting"));
        app.MapGet("/v1/operator/runs/{id}", Recovery.Inspect);
        app.MapPost("/v1/operator/runs/{id}/reconcile", Recovery.Reconcile);
        app.MapGet("/health/live", () => Results.Ok());
        app.MapGet("/health/ready", (Execution execution) => execution.Ready ? Results.Ok() : Results.StatusCode(503));
        app.MapGet("/v1/resources", (Skills catalog, string? type, int? offset, int? limit) =>
        {
            if (offset is < 0 or > 512 || limit is < 1 or > 128) throw new ApiError(422, "resource_page_limit");
            return catalog.Metadata.Concat(Catalog.Resources).Where(r => type == null || r.Type == type).Skip(offset ?? 0).Take(limit ?? 128);
        });
        app.MapGet("/v1/runs/{id}/resources", (string id, HttpContext ctx, RunStore db) => db.Resolved(Protocol.Owner(ctx), id));
        app.MapGet("/v1/capabilities", () => Protocol.Capabilities);
        app.MapGet("/v1/runs/{id}/external", (HttpContext ctx, RunStore db, string id) => db.ExternalStatus(Protocol.Owner(ctx), id));
        app.MapGet("/v1/runs/{id}/metrics", (HttpContext ctx, RunStore db, string id) => db.Metrics(Protocol.Owner(ctx), id));
        app.MapPost("/v1/runs/{id}/metrics", async (HttpContext ctx, RunStore db, string id) =>
        {
            using var document = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            var data = document.RootElement;
            Fields.Object(data, "name", "value");
            if (!data.TryGetProperty("value", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var value))
                throw new ApiError(422, "invalid_metric");
            return db.RecordMetric(Protocol.Owner(ctx), id, Fields.Text(data, "name", 48) ?? "", value);
        });
        app.MapGet("/v1/history", (HttpContext ctx, RunStore db, string workflow, int? limit) => db.History(Protocol.Owner(ctx), workflow, limit ?? 16));
        app.MapGet("/v1/runs/{id}/annotations", (HttpContext ctx, RunStore db, string id) => db.Annotations(Protocol.Owner(ctx), id));
        app.MapPost("/v1/runs/{id}/annotations", async (HttpContext ctx, RunStore db, string id) =>
        {
            using var body = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            Fields.Object(body.RootElement, "note");
            return db.Annotate(Protocol.Owner(ctx), id, Fields.Text(body.RootElement, "note", 512) ?? throw new ApiError(422, "missing_note"));
        });
        app.MapGet("/v1/runs/{id}/usage", (string id, HttpContext ctx, RunStore db) => db.GetUsage(Protocol.Owner(ctx), id));
        app.MapGet("/v1/sessions", (HttpContext ctx, RunStore db) => db.Sessions(Protocol.Owner(ctx)));
        app.MapGet("/v1/sessions/{id}", (string id, HttpContext ctx, RunStore db) => db.Session(Protocol.Owner(ctx), id));
        app.MapPost("/v1/sessions", async (HttpContext ctx, RunStore db) =>
        {
            using var body = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            return Protocol.CreateSession(db, Protocol.Owner(ctx), body.RootElement, fallback);
        });
        app.MapPost("/v1/workflows/manage/{action}", async (string action, HttpContext ctx, WorkflowLibrary library) =>
        {
            if (!(bool)ctx.Items["operator"]!) throw new ApiError(403, "operator_required");
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            return await library.Manage(action, doc.RootElement);
        });
        app.MapGet("/v1/workflows", () => Protocol.Workflows);
        app.MapGet("/v1/runs", (HttpContext ctx, RunStore db) => db.List(Protocol.Owner(ctx)));
        app.MapGet("/v1/runs/{id}", (string id, HttpContext ctx, RunStore db) => db.Get(Protocol.Owner(ctx), id));
        app.MapPost("/v1/runs", async (HttpContext ctx, RunStore db) =>
        {
            using var body = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            var run = db.Admit(Protocol.Owner(ctx), Submission.Parse(body.RootElement, ctx.Request.Headers["Idempotency-Key"].FirstOrDefault(), fallback, db, Protocol.Owner(ctx)));
            return Results.Accepted($"/v1/runs/{run.RunId}", run);
        });
        app.MapPost("/v1/runs/{id}/cancel", (string id, HttpContext ctx, RunStore db) => db.Cancel(Protocol.Owner(ctx), id));
        app.MapGet("/v1/runs/{id}/stream", Replay.Stream);
        foreach (var route in new[] { "events", "trace" })
            app.MapGet("/v1/runs/{id}/" + route, (string id, long? afterSequence, string? eventType, string? activityId, HttpContext ctx, RunStore db) =>
                db.Events(Protocol.Owner(ctx), id, afterSequence is < 0 ? throw new ApiError(422, "invalid_cursor") : afterSequence ?? 0, replay: route == "events", eventType: eventType, activity: activityId, filter: TraceFilter.Parse(name => ctx.Request.Query[name].FirstOrDefault())));
        app.MapGet("/v1/interactions", (HttpContext ctx, string? runId, RunStore db) => db.Interactions(Protocol.DecisionScope(ctx), run: runId));
        app.MapGet("/v1/interactions/{id}", (string id, HttpContext ctx, RunStore db) => Protocol.Interaction(db, Protocol.DecisionScope(ctx), id));
        app.MapPost("/v1/interactions/{id}/respond", async (string id, HttpContext ctx, RunStore db) =>
        {
            using var body = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            return Protocol.Respond(db, id, body.RootElement, Protocol.Owner(ctx), (bool)ctx.Items["operator"]!);
        });
        app.MapGet("/v1/ws", (HttpContext ctx, RunStore db) => Protocol.Socket(ctx, db, fallback));
        await app.RunAsync();

    }
    static byte[] Secret(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (value is not { Length: >= 32 and <= 256 }) throw new InvalidOperationException($"Set {name} to a random token of 32–256 characters");
        ProtectedValues.Register(value);
        return SHA256.HashData(Encoding.UTF8.GetBytes(value));
    }
}
