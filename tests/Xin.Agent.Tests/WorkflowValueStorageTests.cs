using System.Diagnostics;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Microsoft.Extensions.DependencyInjection;
using Xin.Agent.Core;
using Xin.Agent.Workflows;
using Xunit;

namespace Xin.Agent.Tests;

public sealed class WorkflowValueStorageTests
{
    private static async Task<(ServiceProvider Services, ActivityExecutionContext Context)> Context()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa();
        var provider = services.BuildServiceProvider();
        var root = new Sequence();
        var graph = await provider.GetRequiredService<IWorkflowGraphBuilder>().BuildAsync(new Workflow { Root = root });
        var workflow = await WorkflowExecutionContext.CreateAsync(provider, graph, Guid.NewGuid().ToString());
        return (provider, await workflow.CreateActivityExecutionContextAsync(root));
    }

    [Fact]
    public async Task CheckpointRestoresCasesAndInvalidatesReplacedState()
    {
        var (services, context) = await Context();
        await using var owned = services;
        WorkflowDesign graph = new("storage", "Storage", "entry", [new("entry", "Entry", "Workflow Input", "", [])], Data: new(2, []));
        var values = new OperationalValue<JsonElement>[] {
            new Successful<JsonElement>(JsonSerializer.SerializeToElement<object?>(null)),
            new Successful<JsonElement>(JsonSerializer.SerializeToElement(false)),
            new Successful<JsonElement>(JsonSerializer.SerializeToElement(new { code = "application", message = "Successful object" })),
            new OperationalFailure("failed", "Original", new("run", "visit")),
            new OperationalCancelled("cancel", new("run", "visit")) };
        foreach (var value in values)
        {
            CheckpointBaseline.Output(context, graph, graph.Rows[0], ["done"], value);
            var serialized = context.WorkflowExecutionContext.GetProperty<string>("Xin:Values")!;
            context.WorkflowExecutionContext.TransientProperties.Clear();
            Assert.Equal(JsonSerializer.Serialize(value, WorkflowDesign.Json), JsonSerializer.Serialize(CheckpointBaseline.State(context, graph).Values["entry"], WorkflowDesign.Json));
            context.WorkflowExecutionContext.SetProperty("Xin:Values", "{\"version\":1,\"values\":{},\"outcomes\":{},\"continuations\":{}}");
            Assert.Empty(CheckpointBaseline.State(context, graph).Values);
            context.WorkflowExecutionContext.SetProperty("Xin:Values", serialized);
            Assert.Single(CheckpointBaseline.State(context, graph).Values);
        }
    }

    [Fact]
    public async Task WritesDoNotMutateReadSnapshotsAndRejectedWritesDoNotChangeCheckpoint()
    {
        var (services, context) = await Context();
        await using var owned = services;
        WorkflowDesign graph = new("storage", "Storage", "entry", [new("entry", "Entry", "Workflow Input", "", [])], Data: new(2, []));
        var before = CheckpointBaseline.State(context, graph);
        CheckpointBaseline.Output(context, graph, graph.Rows[0], ["done"], new Successful<JsonElement>(JsonSerializer.SerializeToElement(0)));
        Assert.Empty(before.Values);
        var serialized = context.WorkflowExecutionContext.GetProperty<string>("Xin:Values");
        Assert.Throws<JsonException>(() => CheckpointBaseline.Output(context, graph, graph.Rows[0], ["done"], default(OperationalValue<JsonElement>)));
        Assert.Equal(serialized, context.WorkflowExecutionContext.GetProperty<string>("Xin:Values"));
        Assert.Equal(0, Assert.IsType<Successful<JsonElement>>(CheckpointBaseline.State(context, graph).Values["entry"].Value).Value.GetInt32());
    }

    [Fact]
    public async Task MeasureNativePropertySerializationWhenRequested()
    {
        var destination = Environment.GetEnvironmentVariable("XIN_NATIVE_VALUE_BENCHMARK");
        if (destination == null) return;
        var (services, context) = await Context();
        await using var owned = services;
        var serializer = services.GetRequiredService<IWorkflowStateSerializer>();
        var extractor = services.GetRequiredService<IWorkflowStateExtractor>();
        var values = Enumerable.Range(0, 128).ToDictionary(i => "node" + i,
            i => (OperationalValue<JsonElement>)new Successful<JsonElement>(JsonSerializer.SerializeToElement(new { content = new string('x', 8192), index = i })));
        var checkpoint = JsonSerializer.Serialize(new CheckpointBaseline.Checkpoint(1, values, [], []), WorkflowDesign.Json);
        var element = JsonSerializer.Deserialize<JsonElement>(checkpoint);
        var results = new List<object>();
        foreach (var representation in new[] { "string", "element" })
        {
            context.WorkflowExecutionContext.Properties["Xin:Values"] = representation == "string" ? checkpoint : element;
            var state = extractor.Extract(context.WorkflowExecutionContext);
            var serialized = serializer.Serialize(state);
            var restored = serializer.Deserialize(serialized);
            var property = restored.Properties["Xin:Values"];
            var json = representation == "string" ? property.ToString()! : JsonSerializer.Serialize(property);
            Assert.Equal(128, JsonSerializer.Deserialize<CheckpointBaseline.Checkpoint>(json, WorkflowDesign.Json)!.Values.Count);
            var samples = new List<object>();
            for (var sample = 0; sample < 5; sample++)
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var clock = Stopwatch.StartNew();
                for (var i = 0; i < 20; i++) serializer.Serialize(state);
                clock.Stop();
                samples.Add(new { ms = clock.Elapsed.TotalMilliseconds / 20, allocatedBytes = (GC.GetAllocatedBytesForCurrentThread() - allocated) / 20 });
            }
            results.Add(new { representation, persistedBytes = System.Text.Encoding.UTF8.GetByteCount(serialized), samples });
        }
        await File.WriteAllTextAsync(destination, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
    }

    // Opt-in controlled Release microbenchmark. Uses the real checkpoint implementation,
    // excludes host startup, I/O, inference and polling. Raw samples are saved for comparison.
    [Fact]
    public async Task MeasureCheckpointScalingWhenRequested()
    {
        var destination = Environment.GetEnvironmentVariable("XIN_VALUE_BENCHMARK");
        if (destination == null) return;
        var (services, context) = await Context();
        await using var owned = services;
        var results = new List<object>();
        foreach (var count in new[] { 16, 128, 512 })
            foreach (var bytes in new[] { 64, 8192 })
            {
                var rows = Enumerable.Range(0, count).Select(i => new WorkflowRow("node" + i, "Node", "Convert", "", [])).ToArray();
                WorkflowDesign graph = new("storage", "Storage", rows[0].Id, rows, Data: new(2, []));
                context.WorkflowExecutionContext.Properties.Clear();
                context.WorkflowExecutionContext.TransientProperties.Clear();
                var payload = JsonSerializer.SerializeToElement(new { messages = new[] { new { role = "user", content = new string('x', bytes) } } });
                foreach (var row in rows) CheckpointBaseline.Output(context, graph, row, ["done"], new Successful<JsonElement>(payload));
                var checkpointBytes = System.Text.Encoding.UTF8.GetByteCount(context.WorkflowExecutionContext.GetProperty<string>("Xin:Values")!);
                foreach (var mode in new[] { "read", "small-update", "restore" })
                {
                    void Execute()
                    {
                        if (mode == "restore") context.WorkflowExecutionContext.TransientProperties.Clear();
                        if (mode == "small-update") CheckpointBaseline.Output(context, graph, rows[0], ["done"], new Successful<JsonElement>(JsonSerializer.SerializeToElement(1)));
                        else for (var read = 0; read < 5; read++) Assert.True(CheckpointBaseline.State(context, graph).Values.ContainsKey(rows[^1].Id));
                    }
                    Execute();
                    var samples = new List<object>();
                    for (var sample = 0; sample < 5; sample++)
                    {
                        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                        var allocated = GC.GetAllocatedBytesForCurrentThread();
                        var gc = Enumerable.Range(0, 3).Select(GC.CollectionCount).ToArray();
                        var clock = Stopwatch.StartNew();
                        for (var iteration = 0; iteration < 10; iteration++) Execute();
                        clock.Stop();
                        samples.Add(new
                        {
                            msPerOperation = clock.Elapsed.TotalMilliseconds / 10,
                            allocatedBytesPerOperation = (GC.GetAllocatedBytesForCurrentThread() - allocated) / 10,
                            collections = Enumerable.Range(0, 3).Select(i => GC.CollectionCount(i) - gc[i]).ToArray(),
                            heapBytes = GC.GetTotalMemory(false),
                            rssBytes = Process.GetCurrentProcess().WorkingSet64
                        });
                    }
                    results.Add(new { count, payloadBytes = bytes, mode, checkpointBytes, samples });
                }
            }
        await File.WriteAllTextAsync(destination, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
    }
}
