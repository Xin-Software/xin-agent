using Resource = Xin.Agent.Core.Resource;
using Xin.Agent.Core;
using Xin.Agent.Workflows;
using Xin.Agent.Tools;
using Xin.Agent.Persistence.Sqlite;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using OpenTelemetry.Resources;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Persistence.Dapper.Extensions;
using Elsa.Persistence.Dapper.Services;
using FluentMigrator.Runner;
using Microsoft.Data.Sqlite;

namespace Xin.Agent.Hosting;

public static class HostApplication
{
    public static async Task RunAsync(string[] args, Catalog? capabilities = null, LocalPrincipals? principals = null, IReadOnlyList<IXinModule>? modules = null,
        IReadOnlyDictionary<string, string?>? settings = null, CancellationToken stoppingToken = default)
    {

        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Xin Agent requires Linux");
        modules ??= [new LocalToolsModule(), new DelegationModule()];
        if (args is ["--admin", .. var commands])
        {
            Environment.ExitCode = await Administration.Execute(commands, modules);
            return;
        }
        var builder = WebApplication.CreateSlimBuilder(args);
        var configuration = new ConfigurationBuilder();
        if (settings?.GetValueOrDefault("Installed") != "true") configuration.AddEnvironmentVariables();
        if (settings != null) configuration.AddInMemoryCollection(settings);
        var config = configuration.Build();
        modules = modules.Where(m => m is not IConfigurableModule module || config.GetValue($"Modules:{module.Section}:Enabled", true)).ToArray();
        foreach (var module in modules.OfType<IConfigurableModule>()) module.ValidateConfiguration(config);
        var slots = int.Parse(config["XIN_EXECUTION_SLOTS"] ?? "1");
        if (slots is < 1 or > 8) throw new InvalidDataException("Execution slots must be between one and eight");
        builder.Services.AddSingleton(new ExecutionConcurrency(slots));
        var catalog = capabilities ?? new Catalog();
        builder.Services.AddSingleton(catalog);
        principals ??= LocalPrincipals.Dedicated;
        catalog.RegisterPrincipal(principals.Runner);
        catalog.RegisterPrincipal(principals.Operator);
        builder.Services.AddSingleton(principals);
        builder.Logging.SetMinimumLevel(Enum.Parse<LogLevel>(config["XIN_LOG_LEVEL"] ?? "Warning", true));
        builder.Logging.AddFilter("Elsa.Workflows.Middleware.Activities.ExceptionHandlingMiddleware", LogLevel.None);
        var runner = Secret(catalog, config, "XIN_RUNNER_TOKEN");
        var human = Secret(catalog, config, "XIN_OPERATOR_TOKEN");
        if (CryptographicOperations.FixedTimeEquals(runner, human))
            throw new InvalidOperationException("Configure distinct runner and operator credentials");
        var directory = Path.GetFullPath(config["XIN_STATE"] ?? "xin-state");
        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if ((File.GetUnixFileMode(directory) & (UnixFileMode)63) != 0)
            throw new InvalidOperationException("The state directory must be private (0700)");
        using var writer = new FileStream(Path.Combine(directory, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var types = new TypeAdministration(directory, catalog);
        catalog.Types = types.Read();
        builder.Services.AddSingleton(types);
        var database = Path.Combine(directory, "elsa.db");
        if (File.Exists(database))
        {
            using var existing = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            existing.Open();
            using var schema = existing.CreateCommand();
            schema.CommandText = "SELECT 1 FROM sqlite_schema WHERE name='__EFMigrationsHistory'";
            if (schema.ExecuteScalar() != null)
                throw new InvalidDataException("EF workflow database detected. Start the Dapper host with a fresh XIN_STATE directory.");
        }
        else if (File.Exists(Path.Combine(directory, "xin.db")))
            throw new InvalidDataException("Application ledger without its Elsa database. Restore the pair or use a fresh XIN_STATE directory.");
        var connection = new SqliteConnectionStringBuilder { DataSource = database }.ToString();
        foreach (var gate in new[] { "choice", "text", "structured" }) catalog.Register(gate, $"xin-{gate}-v2");
        builder.Services.AddSingleton<IWorkflowInvocations>(sp => sp.GetRequiredService<RunStore>());
        foreach (var module in modules) module.Configure(builder.Services, catalog, directory, config);
        var eventSecret = config["XIN_EVENT_SECRET"];
        var source = config["XIN_EVENT_SOURCE"] ?? "configured-source";
        EventIngress? ingress = null;
        var apiToken = config["XIN_EVENT_TOKEN"];
        var previous = config["XIN_PREVIOUS_EVENT_SECRET"];
        if (previous != null && eventSecret == null) throw new InvalidDataException("Previous event secret requires a current signing key");
        if (eventSecret != null || apiToken != null)
        {
            if (source.Length is 0 or > 64 || !source.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                throw new InvalidDataException("Invalid event source");
            var hashes = new List<byte[]> { human, runner };
            byte[]? tokenHash = null;
            foreach (var name in new[] { "XIN_EVENT_TOKEN", "XIN_EVENT_SECRET", "XIN_PREVIOUS_EVENT_SECRET" })
            {
                if (config[name] == null) continue;
                var hash = Secret(catalog, config, name);
                if (hashes.Any(other => CryptographicOperations.FixedTimeEquals(hash, other)))
                    throw new InvalidDataException("Configure distinct source and user credentials");
                hashes.Add(hash);
                if (name == "XIN_EVENT_TOKEN") tokenHash = hash;
            }
            builder.Services.AddSingleton(sp => new ResumeInput("wait-event", sp.GetRequiredService<RunStore>().EventValue, "Wait for event", sp.GetRequiredService<RunStore>().HasEventReceipt));
            ingress = new EventIngress(source, new[] { eventSecret, previous }.OfType<string>().ToArray(), tokenHash);
            catalog.Register("wait-event", "xin-wait-event-v2");
        }
        var skills = new Skills(config["XIN_SKILLS"]);
        builder.Services.AddSingleton(skills);
        catalog.RegisterResources(skills);
        builder.Services.AddSingleton(new Profiles(config["XIN_PROFILES"], skills, catalog));
        if (ingress != null) catalog.AddResource(new Resource("event-subscription", source, 1, "v1", "Signed external event source"));
        if (skills.Metadata.Any()) catalog.Register("skill", "xin-skill-v2");
        var limits = config["XIN_LIMITS"] != null ? ExecutionLimits.Load(config["XIN_LIMITS"]) : ExecutionLimits.Validate(config.GetSection("Limits").Get<ExecutionLimits>() ?? new());
        var policyDigest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(limits)));
        catalog.AddResource(new Resource("execution-policy", "default", 1, policyDigest, "Run-level resource limits"));
        if (config["XIN_INVOCATION_LIMITS"] != null || config.GetSection("Invocation").Exists())
        {
            catalog.CallLimits = config["XIN_INVOCATION_LIMITS"] is { } path ? InvocationLimits.Load(path) : InvocationLimits.Validate(config.GetSection("Invocation").Get<InvocationLimits>()!);
            catalog.AddResource(new("execution-policy", "invocations", 1,
                Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(catalog.CallLimits))), "Workflow invocation limits"));
        }
        CallableWorkflow.Load(catalog, config["XIN_CALLABLES"]);
        catalog.SealPolicy(catalog.Resources.SingleOrDefault(r => r.Type == "endpoint" && r.Id == "delegation")?.Revision, limits);
        var workflows = config["XIN_WORKFLOWS"];
        catalog.ShowExamples = config["XIN_EXAMPLE_WORKFLOWS"] == "1";
        if (!int.TryParse(config["XIN_WORKFLOW_CACHE_ENTRIES"] ?? "16", out var capacity) || capacity is < 1 or > 256)
            throw new InvalidDataException("Workflow cache capacity must be between 1 and 256");
        builder.Services.AddSingleton(new WorkflowDirectory(Path.GetFullPath(workflows ?? Path.Combine(directory, "workflows")), capacity));
        builder.Services.AddSingleton<WorkflowLibrary>();
        var fallback = config["XIN_DEFAULT_WORKFLOW"];

        builder.WebHost.UseUrls($"http://127.0.0.1:{int.Parse(config["XIN_PORT"] ?? "7331")}");
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = 65536;
            k.Limits.MaxConcurrentConnections = 64;
            k.Limits.MaxConcurrentUpgradedConnections = 32;
        });
        var telemetry = builder.Services.AddOpenTelemetry().ConfigureResource(r => r.AddService("xin-agent"));
        var export = config["OTEL_EXPORTER_OTLP_ENDPOINT"] != null;
        telemetry.WithTracing(t => { t.AddSource(Observability.Name); if (export) t.AddOtlpExporter(o => o.Endpoint = new Uri(config["OTEL_EXPORTER_OTLP_ENDPOINT"]!)); });
        telemetry.WithMetrics(m => { m.AddMeter(Observability.Name); if (export) m.AddOtlpExporter(o => o.Endpoint = new Uri(config["OTEL_EXPORTER_OTLP_ENDPOINT"]!)); });
        builder.Services.AddSingleton<Elsa.Workflows.IActivityExecutionPipelineContributor, ActivityEvidence>();
        builder.Services.AddSingleton<Elsa.Workflows.IActivityExecutionPipelineContributor, FlowchartExecution>();
        var elsa = builder.Services.CreateModule();
        elsa.Configure<Elsa.Common.Features.MediatorFeature>();
        elsa.Configure<Elsa.Workflows.Features.FlowchartFeature>();
        // Native instance locks serialize dispatcher and background-bookmark resumes before
        // either loads state. The local client alone permits competing checkpoint writes.
        elsa.Configure<Elsa.Workflows.Runtime.Distributed.Features.DistributedRuntimeFeature>();
        builder.Services.Configure<Elsa.Common.DistributedHosting.DistributedLockingOptions>(options =>
            options.AllowLocalLockProviderInDistributedRuntime = true); // Xin remains a single-host SQLite server.
        elsa.UseWorkflows(w => w.WithDefaultWorkflowExecutionPipeline().WithDefaultActivityExecutionPipeline());
        elsa.AddActivity<Elsa.Workflows.Activities.Workflow>();
        elsa.AddActivity<Elsa.Workflows.Activities.Sequence>();
        elsa.AddActivity<Elsa.Workflows.Activities.Parallel>();
        elsa.AddActivity<Elsa.Workflows.Activities.If>();
        elsa.AddActivity<Elsa.Workflows.Activities.Flowchart.Activities.Flowchart>();
        elsa.AddActivity<Elsa.Workflows.Runtime.Activities.Event>();
        elsa.AddActivity<WorkflowBlock>();
        elsa.AddActivity<AsyncOperationBlock>();
        builder.Services.AddSingleton<OperationTokens>();
        builder.Services.AddNotificationHandler<OperationResumed>();
        elsa.AddWorkflowActivities();
        elsa.AddNativeMemoryTypes();
        if (ingress != null) elsa.AddWorkflowActivity<WaitForEvent>(new("Wait for event", [], ["done"], [], ["result"],
            InputSchema: JsonSerializer.SerializeToElement(new { type = "null" }), OutputSchema: JsonSerializer.SerializeToElement(new { type = "string" })));
        foreach (var module in modules) module.RegisterActivities(elsa);
        elsa.AddAuthorableActivity<ReadSkill>();
        elsa.UseDapper(store =>
        {
            store.DbConnectionProvider = _ => new SqliteDbConnectionProvider(connection);
            store.UseMigrations(runner => runner.AddSQLite().WithGlobalConnectionString(connection)
                .ScanIn(typeof(Elsa.Persistence.Dapper.Migrations.Management.Initial).Assembly, typeof(WorkflowParentIndex).Assembly).For.Migrations());
        });
        elsa.UseWorkflowManagement(management =>
        {
            management.UseDapper();
            // Xin owns public execution records. Optional native payloads stay excluded;
            // operationResult is a mandatory context receipt, independent of log output capture.
            management.SetDefaultLogPersistenceMode(Elsa.Workflows.LogPersistence.LogPersistenceMode.Exclude);
        });
        elsa.UseWorkflowRuntime(runtime => runtime.UseDapper());
        elsa.Apply();
        if (!bool.Parse(config["XIN_ENGINE_DIAGNOSTICS"] ?? "false"))
        {
            builder.Services.AddScoped<Elsa.Workflows.Runtime.ILogRecordSink<Elsa.Workflows.Runtime.Entities.ActivityExecutionRecord>, DisabledEngineDiagnostics>();
            builder.Services.AddScoped<Elsa.Workflows.Runtime.ILogRecordSink<Elsa.Workflows.Runtime.Entities.WorkflowExecutionLogRecord>, DisabledEngineDiagnostics>();
        }
        var databaseMiB = int.Parse(config["XIN_DATABASE_MIB"] ?? "512");
        builder.Services.AddSingleton<ActiveRunRegistry>();
        builder.Services.AddSingleton(sp => new RunStore(Path.Combine(directory, "xin.db"), limits, databaseMiB, catalog, sp.GetRequiredService<ActiveRunRegistry>(), bool.Parse(config["XIN_CAPTURE_EVIDENCE"] ?? "true")));
        builder.Services.AddSingleton<IRunAdmission>(sp => sp.GetRequiredService<RunStore>());
        builder.Services.AddSingleton<ISessionStore>(sp => sp.GetRequiredService<RunStore>());
        builder.Services.AddSingleton<IResourceAccounting>(sp => sp.GetRequiredService<RunStore>().Accounting);
        builder.Services.AddSingleton<IExecutionRecords>(sp => sp.GetRequiredService<RunStore>());
        builder.Services.AddSingleton<IExecutionJournal>(sp => sp.GetRequiredService<RunStore>());
        builder.Services.AddSingleton<IWorkflowDefinitions>(sp => sp.GetRequiredService<RunStore>().Definitions);
        builder.Services.AddSingleton<IHumanInteractions>(sp => sp.GetRequiredService<RunStore>());
        builder.Services.AddSingleton<IRunDispatch>(sp => sp.GetRequiredService<RunStore>());
        builder.Services.AddSingleton<IBlockState>(sp => sp.GetRequiredService<RunStore>());
        builder.Services.AddSingleton<IResourceUse>(sp => sp.GetRequiredService<RunStore>());
        builder.Services.AddSingleton<IToolOperations>(sp => sp.GetRequiredService<RunStore>());
        builder.Services.AddSingleton<Execution>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Execution>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<WorkflowLibrary>());
        if (modules.Any(module => module is LocalToolsModule))
            builder.Services.AddSingleton(new ToolRegistration(directory, catalog));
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
                    ctx.Items[typeof(ExecutionPrincipal)] = isHuman ? principals.Operator : principals.Runner;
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
        foreach (var module in modules.OfType<IHttpModule>()) module.MapEndpoints(app);
        if (ingress != null) app.MapPost("/v1/events", (HttpContext ctx, RunStore db, Execution execution) =>
            execution.Ready ? ingress.Receive(ctx, db) : throw new ApiError(503, "starting"));
        app.MapGet("/v1/operator/runs/{id}", Recovery.Inspect);
        app.MapPost("/v1/operator/runs/{id}/reconcile", Recovery.Reconcile);
        app.MapGet("/health/live", () => Results.Ok());
        app.MapMethods("/health/ready", ["HEAD", "GET"], (HttpContext ctx, Execution execution) =>
        {
            ctx.Response.Headers["X-Xin-Pid"] = Environment.ProcessId.ToString();
            return execution.Ready ? Results.Ok() : Results.StatusCode(503);
        });
        app.MapGet("/v1/models/{provider}", (HttpContext ctx, string provider, bool? refresh) =>
            Protocol.DiscoverModels(ctx, catalog, provider, refresh == true));
        app.MapGet("/v1/types/{id}/dependencies", (string id, HttpContext ctx) =>
        {
            if (!Protocol.Principal(ctx).IsOperator) throw new ApiError(403, "operator_required");
            if (!WorkflowDesign.Identifier(id)) throw new ApiError(422, "invalid_type_id");
            return types.References(id);
        });
        app.MapGet("/v1/types", () => catalog.Types);
        app.MapPost("/v1/types/{action}", (string action, JsonElement data, HttpContext ctx) =>
            types.Manage(action, data, Protocol.Principal(ctx).IsOperator));
        app.MapGet("/v1/resources", (HttpContext ctx, string? type, int? offset, int? limit) =>
        {
            if (offset is < 0 or > 512 || limit is < 1 or > 128) throw new ApiError(422, "resource_page_limit");
            return catalog.Discover(Protocol.Owner(ctx)).Where(r => type == null || r.Type == type).Skip(offset ?? 0).Take(limit ?? 128);
        });
        app.MapGet("/v1/runs/{id}/resources", (string id, HttpContext ctx, RunStore db) => db.Resolved(Protocol.Owner(ctx), id));
        app.MapGet("/v1/capabilities", (HttpContext ctx) => Protocol.Capabilities(catalog, ctx.RequestServices.GetService<ToolRegistration>() != null));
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
        app.MapGet("/v1/runs/{id}/children", (string id, HttpContext ctx, RunStore db) => db.Children(Protocol.Owner(ctx), id));
        app.MapGet("/v1/runs/{id}/usage", (string id, bool? inclusive, HttpContext ctx, IResourceAccounting db) => db.GetUsage(Protocol.Owner(ctx), id, inclusive ?? true));
        app.MapGet("/v1/sessions", (HttpContext ctx, ISessionStore db) => db.Sessions(Protocol.Owner(ctx)));
        app.MapGet("/v1/sessions/{id}", (string id, HttpContext ctx, ISessionStore db) => db.Session(Protocol.Owner(ctx), id));
        app.MapPost("/v1/sessions", async (HttpContext ctx, ISessionStore db) =>
        {
            using var body = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            return Protocol.CreateSession(db, Protocol.Owner(ctx), body.RootElement, fallback);
        });
        app.MapPost("/v1/workflows/manage/{action}", async (string action, HttpContext ctx, WorkflowLibrary library) =>
        {
            if (!Protocol.Principal(ctx).IsOperator) throw new ApiError(403, "operator_required");
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            return await library.Manage(action, doc.RootElement, Protocol.Owner(ctx));
        });
        app.MapGet("/v1/workflows", () => Protocol.Workflows(catalog));
        app.MapGet("/v1/executions", (HttpContext ctx, RunStore db, string? after, int? limit, string? workflow, string? status) => db.Executions(Protocol.Owner(ctx), after, limit ?? 50, workflow, status));
        app.MapGet("/v1/executions/{id}", (HttpContext ctx, RunStore db, string id) => db.Execution(Protocol.Owner(ctx), id));
        app.MapGet("/v1/executions/{id}/occurrences", (HttpContext ctx, RunStore db, string id, string? after, int? limit) => db.Occurrences(Protocol.Owner(ctx), id, after, limit ?? 50));
        app.MapGet("/v1/executions/{id}/occurrences/{occurrence}", (HttpContext ctx, RunStore db, string id, string occurrence) => db.Occurrence(Protocol.Owner(ctx), id, occurrence));
        app.MapGet("/v1/executions/{id}/occurrences/{occurrence}/evidence/{direction}/{port}", (HttpContext ctx, RunStore db, string id, string occurrence, string direction, string port) => db.EvidenceValue(Protocol.Owner(ctx), id, occurrence, direction, port));
        app.MapGet("/v1/executions/{id}/models", (HttpContext ctx, RunStore db, string id, string? after, int? limit) => db.ModelInvocations(Protocol.Owner(ctx), id, after, limit ?? 50));
        app.MapGet("/v1/executions/{id}/tools", (HttpContext ctx, RunStore db, string id, string? after, int? limit) => db.ToolInvocations(Protocol.Owner(ctx), id, after, limit ?? 50));
        app.MapGet("/v1/runs", (HttpContext ctx, IRunAdmission db) => db.List(Protocol.Owner(ctx)));
        app.MapGet("/v1/runs/{id}", (string id, HttpContext ctx, IRunAdmission db) => db.Get(Protocol.Owner(ctx), id));
        app.MapPost("/v1/runs", async (HttpContext ctx, IRunAdmission db) =>
        {
            using var body = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            var run = db.Admit(Protocol.Owner(ctx), Submission.Parse(body.RootElement, ctx.Request.Headers["Idempotency-Key"].FirstOrDefault(), fallback, db, Protocol.Owner(ctx), Protocol.Principal(ctx).IsOperator));
            return Results.Accepted($"/v1/runs/{run.RunId}", run);
        });
        app.MapPost("/v1/runs/{id}/cancel", (string id, HttpContext ctx, IRunAdmission db) => db.Cancel(Protocol.Owner(ctx), id));
        app.MapGet("/v1/runs/{id}/stream", Replay.Stream);
        foreach (var route in new[] { "events", "trace" })
            app.MapGet("/v1/runs/{id}/" + route, (string id, long? afterSequence, string? eventType, string? activityId, HttpContext ctx, IExecutionJournal db) =>
                db.Events(Protocol.Owner(ctx), id, afterSequence is < 0 ? throw new ApiError(422, "invalid_cursor") : afterSequence ?? 0, replay: route == "events", eventType: eventType, activity: activityId, filter: TraceFilter.Parse(name => ctx.Request.Query[name].FirstOrDefault())));
        app.MapGet("/v1/interactions", (HttpContext ctx, string? runId, IHumanInteractions db) => db.Interactions(Protocol.DecisionScope(ctx), run: runId));
        app.MapGet("/v1/interactions/{id}", (string id, HttpContext ctx, RunStore db) => Protocol.Interaction(db, Protocol.DecisionScope(ctx), id));
        app.MapPost("/v1/interactions/{id}/respond", async (string id, HttpContext ctx, RunStore db) =>
        {
            using var body = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            return Protocol.Respond(db, id, body.RootElement, Protocol.Owner(ctx), Protocol.Principal(ctx).IsOperator);
        });
        app.MapGet("/v1/ws", (HttpContext ctx, RunStore db) => Protocol.Socket(ctx, db, fallback));
        await app.RunAsync(stoppingToken);

    }
    static byte[] Secret(Catalog catalog, IConfiguration config, string name)
    {
        var value = config[name];
        if (value is not { Length: >= 32 and <= 256 }) throw new InvalidOperationException($"Set {name} to a random token of 32–256 characters");
        catalog.Secrets.Register(value);
        return SHA256.HashData(Encoding.UTF8.GetBytes(value));
    }
}
