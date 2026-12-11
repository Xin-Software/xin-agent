using System.Text.Json;
using Elsa.Extensions;
using Elsa.Persistence.Dapper.Extensions;
using Elsa.Persistence.Dapper.Services;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Activities.Flowchart.Options;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Models;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Messages;
using FluentMigrator.Runner;
using Microsoft.Data.Sqlite;
using Xin.Agent.Core;
using Xin.Agent.Workflows;

namespace PortProbe;

internal static class NativeMemoryProbe
{
    public static async Task Run(string phase, string directory)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        Directory.SetCurrentDirectory(directory);
        var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "memory.db") }.ToString();
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.Configure<Elsa.Common.Serialization.SerializationTypeOptions>(options => { options.AddTypeAlias<OperationalValue<JsonElement>?>("ProbeOperational"); options.AddTypeAlias<OperationalValue<JsonElement>>("ProbeOperationalValue"); });
        builder.Services.Configure<Elsa.Common.DistributedHosting.DistributedLockingOptions>(options => options.AllowLocalLockProviderInDistributedRuntime = true);
        var strict = Environment.GetEnvironmentVariable("XIN_NATIVE_DRIVER") == "strict";
        builder.Services.AddElsa(elsa =>
        {
            elsa.Configure<Elsa.Workflows.Runtime.Distributed.Features.DistributedRuntimeFeature>();
            if (strict) elsa.AddNativeMemoryTypes();
            elsa.AddTypeAlias<OperationalValue<JsonElement>?>("ProbeOperational");
            elsa.UseWorkflows(w => w.WithDefaultWorkflowExecutionPipeline().WithDefaultActivityExecutionPipeline());
            elsa.AddActivity<MemoryProduce>();
            elsa.AddActivity<MemoryConsume>();
            elsa.AddActivity<MemoryPause>();
            elsa.AddActivity<MemoryJoinConsume>();
            elsa.AddActivity<MemoryEmpty>();
            elsa.AddActivity<MemoryBackground>();
            elsa.AddActivity<MemoryPublish>();
            elsa.UseDapper(store =>
            {
                store.DbConnectionProvider = _ => new SqliteDbConnectionProvider(connection);
                store.UseMigrations(runner => runner.AddSQLite().WithGlobalConnectionString(connection)
                    .ScanIn(typeof(Elsa.Persistence.Dapper.Migrations.Management.Initial).Assembly).For.Migrations());
            });
            elsa.UseWorkflowManagement(management => management.UseDapper());
            elsa.UseWorkflowRuntime(runtime => runtime.UseDapper());
        });
        builder.Services.Configure<FlowchartOptions>(options => options.DefaultExecutionMode = FlowchartExecutionMode.TokenBased);
        using var host = builder.Build();
        await host.StartAsync();
        try
        {
            var runtime = host.Services.GetRequiredService<IWorkflowRuntime>();
            foreach (var kind in new[] { "null", "zero", "false", "empty", "object", "array", "failure", "cancelled", "missing", "join", "loop", "background", "background-join" })
            {
                var client = await runtime.CreateClientAsync("native-memory-" + kind);
                if (phase == "memory-start")
                {
                    var variable = new Variable<OperationalValue<JsonElement>?> { Name = "value", Id = "value", StorageDriverType = strict ? typeof(OperationalStorageDriver) : typeof(WorkflowInstanceStorageDriver) };
                    var second = new Variable<int> { Name = "second", Id = "second", StorageDriverType = typeof(WorkflowInstanceStorageDriver) };
                    IActivity root = new Sequence
                    {
                        Id = "root",
                        Variables = [variable, second],
                        Activities = [new MemoryProduce { Id = "produce", Kind = kind, Value = new(variable), Count = new(second) },
                            new MemoryConsume { Id = "before", Kind = kind, Value = new(variable), Count = new(second) },
                            new MemoryPause { Id = "pause" },
                            new MemoryConsume { Id = "after", Kind = kind, Value = new(variable), Count = new(second) }]
                    };
                    if (kind == "background")
                    {
                        var receipt = new Variable<string> { Name = "receipt", Id = "receipt", StorageDriverType = typeof(WorkflowInstanceStorageDriver) };
                        ((Sequence)root).Variables.Add(receipt);
                        ((Sequence)root).Activities = [new MemoryBackground { Id = "background", RunAsynchronously = true, Receipt = new(receipt), Count = new(second) },
                            new MemoryPublish { Receipt = new(receipt), Value = new(variable) }, new MemoryPause { Id = "pause" },
                            new MemoryConsume { Id = "after", Kind = "object", Value = new(variable), Count = new(second) }];
                    }
                    if (kind is "join" or "background-join")
                    {
                        var leftValue = new Variable<OperationalValue<JsonElement>?> { Name = "left", Id = "left", StorageDriverType = strict ? typeof(OperationalStorageDriver) : typeof(WorkflowInstanceStorageDriver) };
                        var rightValue = new Variable<OperationalValue<JsonElement>?> { Name = "right", Id = "right", StorageDriverType = strict ? typeof(OperationalStorageDriver) : typeof(WorkflowInstanceStorageDriver) };
                        var fork = new MemoryProduce { Id = "fork", Kind = "zero" };
                        var left = new Sequence { Id = "left", Activities = [new MemoryProduce { Kind = "failure", Value = new(leftValue) }, new MemoryPause { Id = "left-pause" }] };
                        var right = new Sequence { Id = "right", Activities = [new MemoryProduce { Kind = "cancelled", Value = new(rightValue) }, new MemoryPause { Id = "right-pause" }] };
                        if (kind == "background-join")
                        {
                            foreach (var (branch, target, outcome) in new[] { (left, leftValue, "failure"), (right, rightValue, "cancelled") })
                            {
                                var receipt = new Variable<string> { Id = branch.Id + "Receipt", Name = branch.Id + "Receipt", StorageDriverType = typeof(WorkflowInstanceStorageDriver) };
                                branch.Variables.Add(receipt);
                                branch.Activities = [new MemoryBackground { Id = branch.Id + "Work", RunAsynchronously = true, Kind = outcome, Receipt = new(receipt) },
                                    new MemoryPublish { Receipt = new(receipt), Value = new(target) }, new MemoryPause { Id = branch.Id + "-pause" }];
                            }
                        }
                        var join = new FlowJoin { Id = "join", Mode = new(FlowJoinMode.WaitAll) };
                        var consume = new MemoryJoinConsume { Id = "consume", Left = new(leftValue), Right = new(rightValue) };
                        root = new Flowchart
                        {
                            Id = "root",
                            Variables = [leftValue, rightValue],
                            Activities = [fork, left, right, join, consume],
                            Connections = [new(fork, left), new(fork, right), new(left, join), new(right, join), new(join, consume)]
                        };
                    }
                    if (kind == "loop")
                    {
                        root = new ForEach
                        {
                            Items = new(new object[] { 1, 2, 3 }),
                            Id = "loop",
                            Body = new Sequence
                            {
                                Id = "iteration",
                                Variables = [variable, second],
                                Activities = [new MemoryEmpty { Value = new(variable) },
                                new MemoryProduce { Kind = "object", Value = new(variable), Count = new(second) }, new MemoryPause { Id = "iteration-pause" },
                                new MemoryConsume { Id = "iteration-read", Kind = "object", Value = new(variable), Count = new(second) }]
                            }
                        };
                    }
                    var imported = await host.Services.GetRequiredService<IWorkflowDefinitionImporter>().ImportAsync(new SaveWorkflowDefinitionRequest
                    {
                        Model = new WorkflowDefinitionModel { Id = "memory-" + kind + "-v1", DefinitionId = "memory-" + kind, Name = kind, Version = 1, Root = root },
                        Publish = true
                    });
                    if (!imported.Succeeded) throw new InvalidOperationException(JsonSerializer.Serialize(imported.ValidationErrors));
                    await client.CreateAndRunInstanceAsync(new() { WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionVersionId(imported.WorkflowDefinition.Id) });
                }
                else
                {
                    var before = await client.ExportStateAsync();
                    if (before.SubStatus == WorkflowSubStatus.Finished) continue;
                    if (before.SubStatus != WorkflowSubStatus.Suspended) throw new Exception(host.Services.GetRequiredService<IWorkflowStateSerializer>().Serialize(before));
                    await client.RunInstanceAsync(new() { BookmarkId = before.Bookmarks.OrderBy(b => b.ActivityId).First().Id });
                }
                var state = await client.ExportStateAsync();
                if (kind is "background" or "background-join" && phase == "memory-start")
                {
                    bool Ready() => kind == "background" ? state.Bookmarks.Any(b => b.ActivityId == "pause") : state.Bookmarks.Count(b => b.ActivityId.EndsWith("-pause", StringComparison.Ordinal)) == 2;
                    var deadline = DateTime.UtcNow.AddSeconds(60);
                    while (state.SubStatus != WorkflowSubStatus.Faulted && !Ready() && DateTime.UtcNow < deadline)
                    { await Task.Delay(50); state = await client.ExportStateAsync(); }
                    if (!Ready()) throw new Exception("Native background completion did not reach the gate: " + host.Services.GetRequiredService<IWorkflowStateSerializer>().Serialize(state));
                }
                var expected = phase == "memory-start" ? WorkflowSubStatus.Suspended : WorkflowSubStatus.Finished;
                if (kind is "join" or "loop" or "background-join" && state.SubStatus == WorkflowSubStatus.Suspended) expected = WorkflowSubStatus.Suspended;
                if (state.SubStatus != expected) throw new Exception(host.Services.GetRequiredService<IWorkflowStateSerializer>().Serialize(state));
                Console.WriteLine(JsonSerializer.Serialize(new { phase, kind, status = state.SubStatus.ToString(), output = state.Output }));
            }
            if (Environment.GetEnvironmentVariable("XIN_MEMORY_HOLD") == "1")
            {
                Console.WriteLine("MEMORY_DURABLE_READY");
                await Task.Delay(Timeout.Infinite);
            }
        }
        finally { await host.StopAsync(); }
    }
}

[Activity("MemoryProbe")]
internal sealed class MemoryProduce : CodeActivity
{
    public string Kind { get; set; } = "null";
    [Output] public Output<OperationalValue<JsonElement>?> Value { get; set; } = new();
    [Output] public Output<int> Count { get; set; } = new();
    protected override void Execute(ActivityExecutionContext context)
    {
        Count.Set(context, 42);
        if (Kind != "missing") Value.Set(context, Expected(Kind));
    }
    internal static OperationalValue<JsonElement> Expected(string kind) => kind switch
    {
        "failure" => new OperationalFailure("original", "Safe", new("run", "visit")),
        "cancelled" => new OperationalCancelled("source", new("run", "visit")),
        _ => new Successful<JsonElement>(JsonSerializer.Deserialize<JsonElement>(kind switch
        {
            "zero" => "0",
            "false" => "false",
            "empty" => "\"\"",
            "object" => "{\"code\":\"application\",\"message\":\"Success\"}",
            "array" => "[1,2]",
            _ => "null"
        }))
    };
}

[Activity("MemoryProbe")]
internal sealed class MemoryConsume : CodeActivity
{
    public string Kind { get; set; } = "null";
    [Input] public Input<OperationalValue<JsonElement>?> Value { get; set; } = default!;
    [Input] public Input<int> Count { get; set; } = default!;
    protected override void Execute(ActivityExecutionContext context)
    {
        var observed = Value.GetOrDefault(context);
        if (Count.Get(context) != 42) throw new Exception("Independent integer output was lost.");
        if (Kind == "missing")
        {
            if (observed != null) throw new Exception("Unproduced output became present.");
        }
        else if (observed == null || JsonSerializer.Serialize(observed.Value) != JsonSerializer.Serialize(MemoryProduce.Expected(Kind)))
            throw new Exception("Native memory changed an operational case or successful payload.");
        context.WorkflowExecutionContext.Output[Id] = Kind;
    }
}

[Activity("MemoryProbe")]
internal sealed class MemoryPause : Activity
{
    protected override void Execute(ActivityExecutionContext context) => context.CreateBookmark();
}

[Activity("MemoryProbe")]
internal sealed class MemoryJoinConsume : CodeActivity
{
    [Input] public Input<OperationalValue<JsonElement>?> Left { get; set; } = default!;
    [Input] public Input<OperationalValue<JsonElement>?> Right { get; set; } = default!;
    protected override void Execute(ActivityExecutionContext context)
    {
        var left = Left.Get(context)!.Value;
        var right = Right.Get(context)!.Value;
        if (left.Value is not OperationalFailure || right.Value is not OperationalCancelled)
            throw new Exception("Strict Join lost unsuccessful native values.");
        var result = FunctionalInputs.Resolve([new("left", true, left), new("right", true, right)]);
        if (result.Value.Value is not OperationalFailure || result.Contributions.Length != 2) throw new Exception("Functional precedence or provenance changed.");
        context.WorkflowExecutionContext.Output["join"] = JsonSerializer.Serialize(result);
    }
}

[Activity("MemoryProbe")]
internal sealed class MemoryEmpty : CodeActivity
{
    [Input] public Input<OperationalValue<JsonElement>?> Value { get; set; } = default!;
    protected override void Execute(ActivityExecutionContext context)
    {
        if (Value.GetOrDefault(context) != null) throw new Exception("Previous iteration leaked into a new scope.");
        var key = "freshIterations";
        context.WorkflowExecutionContext.Output[key] = context.WorkflowExecutionContext.Output.TryGetValue(key, out var prior)
            ? Convert.ToInt32(prior.ToString()) + 1 : 1;
    }
}

[Activity("MemoryProbe", Kind = ActivityKind.Task, RunAsynchronously = true)]
internal sealed class MemoryBackground : Activity
{
    public string Kind { get; set; } = "object";
    [Output] public Output<string> Receipt { get; set; } = new();
    [Output] public Output<int> Count { get; set; } = new();
    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        if (!context.GetIsBackgroundExecution()) return;
        OperationalValue<JsonElement> result;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        if (Kind == "cancelled") operation.CancelAfter(5);
        try { await Task.Delay(50, operation.Token); result = MemoryProduce.Expected(Kind); }
        catch (OperationCanceledException) when (operation.IsCancellationRequested && !context.CancellationToken.IsCancellationRequested)
        { result = MemoryProduce.Expected("cancelled"); }
        Receipt.Set(context, JsonSerializer.Serialize(result));
        Count.Set(context, 42);
        await context.CompleteActivityAsync();
    }
}

// A qualified boundary adapter, not a competing value store. The receipt crosses Elsa's
// object-typed queue as JSON; only the owning workflow publishes the typed variable.
[Activity("MemoryProbe")]
internal sealed class MemoryPublish : CodeActivity
{
    [Input] public Input<string> Receipt { get; set; } = default!;
    [Output] public Output<OperationalValue<JsonElement>?> Value { get; set; } = new();
    protected override void Execute(ActivityExecutionContext context) =>
        Value.Set(context, JsonSerializer.Deserialize<OperationalValue<JsonElement>>(Receipt.Get(context)));
}
