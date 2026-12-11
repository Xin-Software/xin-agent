using System.Diagnostics;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Microsoft.Extensions.DependencyInjection;
using Xin.Agent.Core;
using Xin.Agent.Workflows;
using Xunit;

namespace Xin.Agent.Tests;

// Native persistence qualification and a frozen checkpoint comparison baseline.
public sealed class NativeMemoryInvestigationTests
{
    private static async Task<(ServiceProvider, ActivityExecutionContext)> Create(bool alias = false)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (alias) services.Configure<Elsa.Common.Serialization.SerializationTypeOptions>(options => options.AddTypeAlias<OperationalValue<JsonElement>>("ProbeOperationalValue"));
        services.AddElsa();
        var provider = services.BuildServiceProvider();
        var root = new Sequence();
        var graph = await provider.GetRequiredService<IWorkflowGraphBuilder>().BuildAsync(new Workflow { Root = root });
        var workflow = await WorkflowExecutionContext.CreateAsync(provider, graph, Guid.NewGuid().ToString());
        var context = await workflow.CreateActivityExecutionContextAsync(root);
        workflow.AddActivityExecutionContext(context);
        return (provider, context);
    }

    [Fact]
    public async Task NativeVariableDriverPreservesOperationalCasesThroughNativeStateSerializer()
    {
        var (services, context) = await Create();
        await using var owned = services;
        var driver = services.GetRequiredService<IStorageDriverManager>().Get(typeof(WorkflowInstanceStorageDriver))!;
        var serializer = services.GetRequiredService<IWorkflowStateSerializer>();
        var extractor = services.GetRequiredService<IWorkflowStateExtractor>();
        var variable = new Variable<OperationalValue<JsonElement>?> { Id = "port", Name = "port", StorageDriverType = typeof(WorkflowInstanceStorageDriver) };
        var storage = new StorageDriverContext(context, variable, default);
        Assert.Null(await driver.ReadAsync(variable.Id, storage));
        OperationalValue<JsonElement>[] cases = [
            new Successful<JsonElement>(JsonSerializer.SerializeToElement<object?>(null)),
            new Successful<JsonElement>(JsonSerializer.SerializeToElement(0)),
            new Successful<JsonElement>(JsonSerializer.SerializeToElement(false)),
            new Successful<JsonElement>(JsonSerializer.SerializeToElement("")),
            new Successful<JsonElement>(JsonSerializer.SerializeToElement(new { code = "application", message = "Not operational" })),
            new Successful<JsonElement>(JsonSerializer.SerializeToElement(new[] { 1, 2 })),
            new OperationalFailure("original", "Safe", new("run", "visit")),
            new OperationalCancelled("source", new("run", "visit")) ];
        foreach (var value in cases)
        {
            await driver.WriteAsync(variable.Id, value, storage);
            var state = serializer.Deserialize(serializer.Serialize(extractor.Extract(context.WorkflowExecutionContext)));
            // A fresh context, not the producer's register/cache.
            var (restoredServices, restored) = await Create();
            await using var restoredOwned = restoredServices;
            foreach (var entry in state.ActivityExecutionContexts.Single().Properties)
                restored.Properties[entry.Key] = entry.Value;
            var read = await driver.ReadAsync(variable.Id, new(restored, variable, default));
            Assert.Equal(JsonSerializer.Serialize(value), JsonSerializer.Serialize(Assert.IsType<OperationalValue<JsonElement>>(read)));
        }
    }

    [Fact]
    public async Task UntypedNativeReceiptAddsMetadataRejectedByStrictUnionButJsonEnvelopeRoundTrips()
    {
        var (services, _) = await Create(alias: true);
        await using var owned = services;
        var serializer = services.GetRequiredService<IPayloadSerializer>();
        OperationalValue<JsonElement> value = new OperationalFailure("original", "Safe", new("run", "visit"));
        var direct = serializer.Serialize(new Dictionary<string, object> { ["value"] = value });
        Assert.Contains("ProbeOperationalValue", direct);
        Assert.Throws<JsonException>(() => serializer.Deserialize<Dictionary<string, object>>(direct));
        var envelope = JsonSerializer.SerializeToElement(value);
        var adapted = serializer.Serialize(new Dictionary<string, object> { ["value"] = envelope });
        var restored = serializer.Deserialize<Dictionary<string, object>>(adapted);
        var json = JsonSerializer.SerializeToElement(restored["value"]);
        Assert.Equal(value, json.Deserialize<OperationalValue<JsonElement>>());
    }

    [Fact]
    public async Task ExistingModuleDiscoveryStillExportsSuccessfulTypesOnly()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(elsa => elsa.AddAuthorableActivity<MemorySchemaModule>());
        await using var provider = services.BuildServiceProvider();
        var catalog = new Catalog();
        await AuthoringExtensions.LoadDescriptors(provider, catalog);
        var descriptor = Assert.Single(catalog.Activities.Values);
        Assert.Equal("integer", descriptor.InputSchema!.Value.GetProperty("type").GetString());
        Assert.Equal("boolean", descriptor.OutputSchema!.Value.GetProperty("type").GetString());
        Assert.DoesNotContain("Operational", descriptor.OutputSchema.Value.GetRawText());
    }

    [Fact]
    public async Task StrictDriverRejectsCorruptionAndManagerDoesNotSuppressIt()
    {
        var (services, context) = await Create();
        await using var owned = services;
        var driver = new OperationalStorageDriver();
        var variable = new Variable<OperationalValue<JsonElement>?> { Id = "strict", Name = "strict", StorageDriverType = typeof(OperationalStorageDriver) };
        context.DynamicVariables.Add(variable);
        context.ExpressionExecutionContext.Memory.Declare(variable);
        var storage = new StorageDriverContext(context, variable, default);
        Assert.Throws<InvalidDataException>(() => driver.ReadAsync(variable.Id, storage));
        await driver.DeleteAsync(variable.Id, storage);
        Assert.Null(await driver.ReadAsync(variable.Id, storage));
        OperationalValue<JsonElement> value = new Successful<JsonElement>(JsonSerializer.SerializeToElement(0));
        await driver.WriteAsync(variable.Id, value, storage);
        Assert.Throws<JsonException>(() => driver.WriteAsync(variable.Id, default(OperationalValue<JsonElement>), storage));
        Assert.Equal(JsonSerializer.Serialize(value), JsonSerializer.Serialize((OperationalValue<JsonElement>)(await driver.ReadAsync(variable.Id, storage))!));
        var entries = context.GetProperty<VariablesDictionary>(WorkflowInstanceStorageDriver.VariablesDictionaryStateKey)!;
        entries[variable.Id] = System.Text.Json.Nodes.JsonNode.Parse("{\"version\":1,\"case\":\"unknown\",\"payload\":null}")!;
        var drivers = new StorageDriverManager([driver]);
        var manager = new OperationalVariablePersistence(drivers, Microsoft.Extensions.Logging.Abstractions.NullLogger<VariablePersistenceManager>.Instance);
        await Assert.ThrowsAsync<JsonException>(() => manager.LoadVariablesAsync(context.WorkflowExecutionContext));
        entries.Remove(variable.Id);
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.LoadVariablesAsync(context.WorkflowExecutionContext));
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.SaveVariablesAsync(context.WorkflowExecutionContext));
    }

    [Fact]
    public async Task StrictDriverRoundTripsThroughNativeStateWithoutUntypedFallback()
    {
        var (services, context) = await Create();
        await using var owned = services;
        var driver = new OperationalStorageDriver();
        var serializer = services.GetRequiredService<IWorkflowStateSerializer>();
        var extractor = services.GetRequiredService<IWorkflowStateExtractor>();
        var variable = new Variable<OperationalValue<JsonElement>?> { Id = "strict", Name = "strict", StorageDriverType = typeof(OperationalStorageDriver) };
        foreach (OperationalValue<JsonElement> value in new OperationalValue<JsonElement>[] {
            new Successful<JsonElement>(JsonSerializer.SerializeToElement<object?>(null)),
            new Successful<JsonElement>(JsonSerializer.SerializeToElement(false)),
            new Successful<JsonElement>(JsonSerializer.SerializeToElement(new { code = "application", message = "Success" })),
            new OperationalFailure("original", "Safe", new("run", "visit")),
            new OperationalCancelled("source", new("run", "visit")) })
        {
            await driver.WriteAsync(variable.Id, value, new(context, variable, default));
            var state = serializer.Deserialize(serializer.Serialize(extractor.Extract(context.WorkflowExecutionContext)));
            context.Properties.Clear();
            foreach (var entry in state.ActivityExecutionContexts.Single().Properties) context.Properties[entry.Key] = entry.Value;
            var restored = await driver.ReadAsync(variable.Id, new(context, variable, default));
            Assert.Equal(JsonSerializer.Serialize(value), JsonSerializer.Serialize((OperationalValue<JsonElement>)restored!));
        }
    }

    [Fact]
    public async Task NativeReferencesKeepTypedObjectIdentityWithoutPerReadSerialization()
    {
        var (services, context) = await Create();
        await using var owned = services;
        var variable = new Variable<OperationalValue<JsonElement>?> { Id = "value", Name = "value" };
        var memory = context.ExpressionExecutionContext.Memory;
        memory.Declare(variable);
        Assert.Null(variable.Get(context));
        var output = new Output<OperationalValue<JsonElement>?>(variable);
        OperationalValue<JsonElement> value = new Successful<JsonElement>(JsonSerializer.SerializeToElement(0));
        output.Set(context, value);
        var input = new Input<OperationalValue<JsonElement>?>(variable);
        Assert.Equal(value, input.Get(context));
        Assert.Same(value.Value, variable.Get(context)!.Value.Value);
        Assert.Same(value.Value, variable.Get(context)!.Value.Value);
    }

    [Fact]
    public async Task CompareParsedCheckpointAndNativeMemoryWhenRequested()
    {
        var destination = Environment.GetEnvironmentVariable("XIN_MEMORY_BENCHMARK");
        if (destination == null) return;
        var results = new List<object>();
        foreach (var count in new[] { 16, 128, 512 })
            foreach (var size in new[] { 64, 8192 })
                foreach (var representation in new[] { "parsed-checkpoint", "native-variable", "native-structured" })
                {
                    var (services, context) = await Create();
                    await using var owned = services;
                    var rows = Enumerable.Range(0, count).Select(i => new WorkflowRow("node" + i, "Node", "Convert", "", [])).ToArray();
                    WorkflowDesign graph = new("storage", "Storage", rows[0].Id, rows, Data: new(2, []));
                    var variables = rows.Select(row => new Variable<OperationalValue<JsonElement>?> { Id = row.Id, Name = row.Id, StorageDriverType = typeof(WorkflowInstanceStorageDriver) }).ToArray();
                    IStorageDriver driver = representation == "native-structured" ? new OperationalStorageDriver() : services.GetRequiredService<IStorageDriverManager>().Get(typeof(WorkflowInstanceStorageDriver))!;
                    var serializer = services.GetRequiredService<IWorkflowStateSerializer>();
                    var extractor = services.GetRequiredService<IWorkflowStateExtractor>();
                    var payload = JsonSerializer.SerializeToElement(new { messages = new[] { new { role = "user", content = new string('x', size) } } });
                    OperationalValue<JsonElement> large = new Successful<JsonElement>(payload);
                    OperationalValue<JsonElement> small = new Successful<JsonElement>(JsonSerializer.SerializeToElement(1));
                    foreach (var variable in variables) context.ExpressionExecutionContext.Memory.Declare(variable);
                    for (var i = 0; i < count; i++)
                        if (representation == "parsed-checkpoint") CheckpointBaseline.Output(context, graph, rows[i], ["done"], large);
                        else variables[i].Set(context.ExpressionExecutionContext, large);
                    void Flush()
                    {
                        if (representation != "parsed-checkpoint")
                            foreach (var variable in variables)
                                driver.WriteAsync(variable.Id, variable.Get(context)!, new(context, variable, default)).GetAwaiter().GetResult();
                    }
                    Flush();
                    foreach (var mode in new[] { "five-reads", "small-update", "large-replacement", "save-boundary", "restore-boundary" })
                    {
                        var persisted = serializer.Serialize(extractor.Extract(context.WorkflowExecutionContext));
                        void Execute()
                        {
                            if (mode == "five-reads")
                                for (var i = 0; i < 5; i++)
                                {
                                    if (representation == "parsed-checkpoint") _ = CheckpointBaseline.State(context, graph).Values[rows[^1].Id];
                                    else _ = variables[^1].Get(context);
                                }
                            else if (mode == "small-update")
                            {
                                if (representation == "parsed-checkpoint") CheckpointBaseline.Output(context, graph, rows[0], ["done"], small);
                                else variables[0].Set(context.ExpressionExecutionContext, small);
                            }
                            else if (mode == "large-replacement")
                            {
                                OperationalValue<JsonElement> replacement = new Successful<JsonElement>(JsonSerializer.SerializeToElement(new { messages = new[] { new { role = "user", content = new string('y', size) } } }));
                                if (representation == "parsed-checkpoint") CheckpointBaseline.Output(context, graph, rows[0], ["done"], replacement);
                                else variables[0].Set(context.ExpressionExecutionContext, replacement);
                            }
                            else if (mode == "save-boundary") { Flush(); _ = serializer.Serialize(extractor.Extract(context.WorkflowExecutionContext)); }
                            else
                            {
                                var restored = serializer.Deserialize(persisted);
                                if (representation == "parsed-checkpoint")
                                {
                                    context.WorkflowExecutionContext.Properties["Xin:Values"] = restored.Properties["Xin:Values"];
                                    context.WorkflowExecutionContext.TransientProperties.Clear();
                                    _ = CheckpointBaseline.State(context, graph);
                                }
                                else
                                {
                                    context.Properties.Clear();
                                    foreach (var property in restored.ActivityExecutionContexts.Single().Properties) context.Properties[property.Key] = property.Value;
                                    foreach (var variable in variables)
                                        variable.Set(context.ExpressionExecutionContext, driver.ReadAsync(variable.Id, new(context, variable, default)).GetAwaiter().GetResult());
                                }
                            }
                        }
                        Execute();
                        var samples = new List<object>();
                        for (var sample = 0; sample < 5; sample++)
                        {
                            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                            var start = GC.GetAllocatedBytesForCurrentThread();
                            var collections = Enumerable.Range(0, 3).Select(GC.CollectionCount).ToArray();
                            var clock = Stopwatch.StartNew();
                            for (var iteration = 0; iteration < 10; iteration++) Execute();
                            clock.Stop();
                            using var process = Process.GetCurrentProcess();
                            samples.Add(new
                            {
                                ms = clock.Elapsed.TotalMilliseconds / 10,
                                allocatedBytes = (GC.GetAllocatedBytesForCurrentThread() - start) / 10,
                                heapBytes = GC.GetTotalMemory(false),
                                rssBytes = process.WorkingSet64,
                                peakBytes = process.PeakWorkingSet64,
                                collections = Enumerable.Range(0, 3).Select(i => GC.CollectionCount(i) - collections[i]).ToArray(),
                                retainedHeapBytesAfterCollection = GC.GetTotalMemory(true)
                            });
                        }
                        results.Add(new { representation, count, payloadBytes = size, mode, stateBytes = System.Text.Encoding.UTF8.GetByteCount(persisted), samples });
                    }
                }
        await File.WriteAllTextAsync(destination, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
    }
}

[Elsa.Workflows.Attributes.Activity("MemoryProbe")]
[Elsa.Workflows.Activities.Flowchart.Attributes.FlowNode("done")]
public sealed class MemorySchemaModule : ModuleActivity<int, bool>
{
    protected override ValueTask<(bool Result, string Outcome)> Evaluate(ActivityExecutionContext context, int input) =>
        ValueTask.FromResult((input > 0, "done"));
}
