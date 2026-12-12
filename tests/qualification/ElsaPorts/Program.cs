using Xin.Agent.Core;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Extensions;
using Elsa.Persistence.Dapper.Extensions;
using Elsa.Persistence.Dapper.Services;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Activities.Flowchart.Options;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Models;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Messages;
using FluentMigrator.Runner;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using PortProbe;

if (args is ["memory-start" or "memory-resume", var memoryDirectory])
{
    await NativeMemoryProbe.Run(args[0], memoryDirectory);
    return;
}

if (
    args.Length != 3
    || args[0] is not ("start" or "resume")
    || args[1] is not ("CounterBased" or "TokenBased")
)
    throw new ArgumentException("Usage: start|resume CounterBased|TokenBased STATE_DIRECTORY");
var directory = Path.GetFullPath(args[2]);
Directory.CreateDirectory(directory);
ScopeProbe.Check(directory, args[0]);
PresenceProbe.Check();
var database = Path.Combine(directory, "elsa.db");
if (args[0] == "start" && File.Exists(database))
    throw new ArgumentException("Use a fresh state directory.");
var connection = new SqliteConnectionStringBuilder { DataSource = database }.ToString();
var builder = Host.CreateApplicationBuilder();
builder.Logging.SetMinimumLevel(LogLevel.Critical);
builder.Services.AddElsa(elsa =>
{
    elsa.AddActivity<Observe>();
    elsa.UseDapper(store =>
    {
        store.DbConnectionProvider = _ => new SqliteDbConnectionProvider(connection);
        store.UseMigrations(runner =>
            runner
                .AddSQLite()
                .WithGlobalConnectionString(connection)
                .ScanIn(typeof(Elsa.Persistence.Dapper.Migrations.Management.Initial).Assembly)
                .For.Migrations()
        );
    });
    elsa.UseWorkflowManagement(management => management.UseDapper());
    elsa.UseWorkflowRuntime(runtime => runtime.UseDapper());
});
builder.Services.Configure<FlowchartOptions>(options =>
    options.DefaultExecutionMode = Enum.Parse<FlowchartExecutionMode>(args[1])
);
using var host = builder.Build();
await host.StartAsync();
try
{
    using var scope = host.Services.CreateScope();
    var services = scope.ServiceProvider;
    var runtime = services.GetRequiredService<IWorkflowRuntime>();
    Console.WriteLine(
        $"Mode={services.GetRequiredService<IOptions<FlowchartOptions>>().Value.DefaultExecutionMode}; StaticUseTokenFlow={Elsa.Workflows.Activities.Flowchart.Activities.Flowchart.UseTokenFlow}"
    );
    foreach (var (name, root) in Cases())
    {
        var client = await runtime.CreateClientAsync(name);
        if (args[0] == "start")
        {
            var modelJson = JsonSerializer.Serialize(
                new
                {
                    id = name + "-v1",
                    definitionId = name,
                    name,
                    version = 1,
                    root,
                }
            );
            var serializer = services.GetRequiredService<IActivitySerializer>();
            var model = serializer.Deserialize<WorkflowDefinitionModel>(modelJson);
            var imported = await services
                .GetRequiredService<IWorkflowDefinitionImporter>()
                .ImportAsync(new SaveWorkflowDefinitionRequest { Model = model, Publish = true });
            if (!imported.Succeeded)
                throw new InvalidOperationException(
                    JsonSerializer.Serialize(imported.ValidationErrors)
                );
            await client.CreateAndRunInstanceAsync(
                new CreateAndRunWorkflowInstanceRequest
                {
                    WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionVersionId(
                        imported.WorkflowDefinition.Id
                    ),
                }
            );
        }
        else
        {
            var previous = await client.ExportStateAsync();
            // Resume one native bookmark per process. Separate invocations exercise database recovery.
            var orderedBookmarks = previous.Bookmarks.OrderBy(b => b.ActivityId);
            var bookmark =
                Environment.GetEnvironmentVariable("PROBE_REVERSE") == "1"
                    ? orderedBookmarks.LastOrDefault()
                    : orderedBookmarks.FirstOrDefault();
            if (bookmark != null && previous.SubStatus == WorkflowSubStatus.Suspended)
                await client.RunInstanceAsync(
                    new RunWorkflowInstanceRequest { BookmarkId = bookmark.Id }
                );
        }
        var state = await client.ExportStateAsync();
        var result = JsonSerializer.Serialize(
            new
            {
                phase = args[0],
                mode = args[1],
                name,
                status = state.SubStatus.ToString(),
                bookmarks = state.Bookmarks.Select(b => b.ActivityId),
                output = state.Output,
            }
        );
        Console.WriteLine(result);
        await File.AppendAllTextAsync(Path.Combine(directory, "observations.jsonl"), result + "\n");
    }
}
finally
{
    await host.StopAsync();
}

static JsonObject Literal(object value, string type) =>
    new()
    {
        ["typeName"] = type,
        ["expression"] = new JsonObject
        {
            ["type"] = "Literal",
            ["value"] = JsonSerializer.SerializeToNode(value),
        },
    };
static JsonObject Node(string id, string type) =>
    new()
    {
        ["id"] = id,
        ["type"] = type,
        ["version"] = 1,
    };
static JsonObject Mark(string id, string outcome = "Done")
{
    var n = Node(id, "PortProbe.Observe");
    n["outcome"] = Literal(outcome, "String");
    return n;
}
static JsonObject Gate(string id)
{
    var n = Node(id, "Elsa.Event");
    n["eventName"] = Literal(id, "String");
    return n;
}
static JsonObject Edge(string source, string target, string port = "Done") =>
    new()
    {
        ["source"] = new JsonObject { ["activity"] = source, ["port"] = port },
        ["target"] = new JsonObject { ["activity"] = target, ["port"] = "In" },
    };
static JsonObject Flow(JsonObject[] nodes, JsonObject[] edges) =>
    new()
    {
        ["id"] = "root",
        ["type"] = "Elsa.Flowchart",
        ["version"] = 1,
        ["start"] = nodes[0]["id"]!.GetValue<string>(),
        ["activities"] = new JsonArray(nodes.Cast<JsonNode>().ToArray()),
        ["connections"] = new JsonArray(edges.Cast<JsonNode>().ToArray()),
    };
static JsonObject MergeNode(string id, string mode)
{
    var node = Mark(id);
    node["customProperties"] = new JsonObject { ["mergeMode"] = mode };
    return node;
}
static JsonObject Fork(string id, params string[] branches)
{
    var node = Node(id, "Elsa.FlowFork");
    node["branches"] = Literal(branches, "Object");
    return node;
}
static JsonObject Decision(string id, bool condition)
{
    var node = Node(id, "Elsa.FlowDecision");
    node["condition"] = Literal(condition, "Boolean");
    return node;
}
static IEnumerable<(string, JsonObject)> ConstructCases()
{
    foreach (var mode in new[] { "Stream", "Cascade", "Merge", "Converge", "Race" })
    {
        foreach (var selected in new[] { true, false })
        {
            var root = Flow(
                [
                    Fork("fork", "tests", "security", "unrelated"),
                    Gate("z-tests"),
                    Decision("condition", selected),
                    Decision("nested", true),
                    Gate("a-review"),
                    Mark("skip"),
                    Mark("nested-skip"),
                    MergeNode("alternatives", mode),
                    MergeNode("join", "Merge"),
                    Mark("end"),
                    Gate("u-unrelated"),
                    Mark("other-end"),
                ],
                [
                    Edge("fork", "z-tests", "tests"),
                    Edge("fork", "condition", "security"),
                    Edge("fork", "u-unrelated", "unrelated"),
                    Edge("condition", "nested", "True"),
                    Edge("condition", "skip", "False"),
                    Edge("nested", "a-review", "True"),
                    Edge("nested", "nested-skip", "False"),
                    Edge("a-review", "alternatives"),
                    Edge("skip", "alternatives"),
                    Edge("nested-skip", "alternatives"),
                    Edge("alternatives", "join"),
                    Edge("z-tests", "join"),
                    Edge("join", "end"),
                    Edge("u-unrelated", "other-end"),
                ]
            );
            yield return ($"explicit-{mode}-{selected}", root);
        }
        var race = Flow(
            [
                Fork("fork", "a", "b", "other"),
                Gate("a"),
                Gate("b"),
                Gate("z-other"),
                MergeNode("merge", mode),
                Mark("end"),
                Mark("other-end"),
            ],
            [
                Edge("fork", "a", "a"),
                Edge("fork", "b", "b"),
                Edge("fork", "z-other", "other"),
                Edge("a", "merge"),
                Edge("b", "merge"),
                Edge("merge", "end"),
                Edge("z-other", "other-end"),
            ]
        );
        yield return ($"concurrent-{mode}", race);
        // Fresh native Flowchart body per For activation; same static activity IDs across iterations.
        var body = Flow(
            [
                Fork("fork", "a", "b"),
                Mark("toggle", "alternate"),
                Gate("a-first"),
                Gate("a-second"),
                MergeNode("alternatives", mode),
                Gate("b"),
                MergeNode("join", "Merge"),
                Mark("iteration-end"),
            ],
            [
                Edge("fork", "toggle", "a"),
                Edge("fork", "b", "b"),
                Edge("toggle", "a-first", "first"),
                Edge("toggle", "a-second", "second"),
                Edge("a-first", "alternatives"),
                Edge("a-second", "alternatives"),
                Edge("alternatives", "join"),
                Edge("b", "join"),
                Edge("join", "iteration-end"),
            ]
        );
        body["id"] = "body";
        var loop = Node("loop", "Elsa.For");
        loop["start"] = Literal(1, "Int32");
        loop["end"] = Literal(2, "Int32");
        loop["body"] = body;
        var sequence = Node("root", "Elsa.Sequence");
        sequence["activities"] = new JsonArray(loop, Mark("end"));
        yield return ($"explicit-loop-{mode}", sequence);
    }
}
static IEnumerable<(string, JsonObject)> Cases()
{
    yield return ("operational-cancel-join", Flow(
        [Fork("fork", "left", "right"), Gate("a-operation"), Mark("publish", "publish-cancelled"),
            Gate("z-operation"), MergeNode("join", "Merge"), Mark("consume", "consume-cancelled")],
        [Edge("fork", "a-operation", "left"), Edge("fork", "z-operation", "right"),
            Edge("a-operation", "publish"), Edge("publish", "join"), Edge("z-operation", "join"), Edge("join", "consume")]));

    yield return (
        "targeted-cancel",
        Flow(
            [
                Fork("fork", "signal", "target", "other"),
                Gate("a-signal"),
                Gate("target"),
                Gate("z-other"),
                Mark("cancel", "cancel-target"),
                Gate("late"),
                Mark("end"),
            ],
            [
                Edge("fork", "a-signal", "signal"),
                Edge("fork", "target", "target"),
                Edge("fork", "z-other", "other"),
                Edge("a-signal", "cancel"),
                Edge("cancel", "late"),
                Edge("late", "end"),
            ]
        )
    );
    foreach (var scenario in ConstructCases())
        yield return scenario;
    foreach (var mode in new[] { "WaitAll", "WaitAllActive", "WaitAny", "Implicit" })
    foreach (var shape in new[] { "parallel", "alternative", "fault", "loop" })
    {
        var start = Mark("start", shape == "alternative" ? "left" : "Done");
        var left = shape == "alternative" ? Mark("left") : Gate("left");
        var right = shape == "fault" ? Mark("right", "throw") : Gate("right");
        var join = mode == "Implicit" ? Mark("join") : Node("join", "Elsa.FlowJoin");
        if (mode != "Implicit")
            join["mode"] = Literal(
                mode,
                "Elsa.Workflows.Activities.Flowchart.Models.FlowJoinMode, Elsa.Workflows.Core"
            );
        var end = Mark("end", shape == "loop" ? "loop" : "Done");
        var edges = new List<JsonObject>
        {
            Edge("start", "left", shape == "alternative" ? "left" : "Done"),
            Edge("start", "right", shape == "alternative" ? "right" : "Done"),
            Edge("left", "join"),
            Edge("right", "join"),
            Edge("join", "end"),
        };
        if (shape == "loop")
            edges.Add(Edge("end", "start", "again"));
        yield return ($"{shape}-{mode}", Flow([start, left, right, join, end], edges.ToArray()));
    }
    var loop = Node("loop", "Elsa.For");
    loop["start"] = Literal(1, "Int32");
    loop["end"] = Literal(2, "Int32");
    var nested = Node("body", "Elsa.Sequence");
    var parallel = Node("parallel", "Elsa.Parallel");
    parallel["activities"] = new JsonArray(Gate("loop-left"), Gate("loop-right"));
    var increment = Mark("increment", "increment");
    increment["count"] = new JsonObject
    {
        ["typeName"] = "Int32",
        ["expression"] = new JsonObject
        {
            ["type"] = "Variable",
            ["value"] = new JsonObject
            {
                ["id"] = "carried",
                ["name"] = "carried",
                ["typeName"] = "Int32",
            },
        },
    };
    increment["number"] = new JsonObject
    {
        ["typeName"] = "Int32",
        ["memoryReference"] = new JsonObject { ["id"] = "carried" },
    };
    nested["activities"] = new JsonArray(parallel, increment);
    loop["body"] = nested;
    var sequence = Node("root", "Elsa.Sequence");
    sequence["variables"] = new JsonArray(
        new JsonObject
        {
            ["id"] = "carried",
            ["name"] = "carried",
            ["typeName"] = "Int32",
            ["value"] = 0,
            ["storageDriverTypeName"] =
                "Elsa.Workflows.Services.WorkflowStorageDriver, Elsa.Workflows.Core",
        }
    );
    sequence["activities"] = new JsonArray(loop, Mark("end"));
    yield return ("structured-loop", sequence);
    foreach (var produced in new[] { true, false })
    {
        var choose = Mark("choose", produced ? "produce" : "skip");
        var producer = Mark("producer");
        producer["count"] = Literal(42, "Int32");
        producer["text"] = Literal("[1,2]", "String");
        producer["number"] = new JsonObject
        {
            ["typeName"] = "Int32",
            ["memoryReference"] = new JsonObject { ["id"] = "number" },
        };
        producer["message"] = new JsonObject
        {
            ["typeName"] = "String",
            ["memoryReference"] = new JsonObject { ["id"] = "message" },
        };
        var consumer = Mark("consumer");
        foreach (
            var (property, id, type) in new[]
            {
                ("count", "number", "Int32"),
                ("text", "message", "String"),
            }
        )
            consumer[property] = new JsonObject
            {
                ["typeName"] = type,
                ["expression"] = new JsonObject
                {
                    ["type"] = "Variable",
                    ["value"] = new JsonObject
                    {
                        ["id"] = id,
                        ["name"] = id,
                        ["typeName"] = type,
                    },
                },
            };
        var root = Flow(
            [choose, producer, Mark("skip"), Gate("wait"), consumer],
            [
                Edge("choose", "producer", "produce"),
                Edge("choose", "skip", "skip"),
                Edge("producer", "wait"),
                Edge("skip", "wait"),
                Edge("wait", "consumer"),
            ]
        );
        root["variables"] = new JsonArray(
            new JsonObject
            {
                ["id"] = "number",
                ["name"] = "number",
                ["typeName"] = "Int32",
                ["storageDriverTypeName"] =
                    "Elsa.Workflows.Services.WorkflowStorageDriver, Elsa.Workflows.Core",
            },
            new JsonObject
            {
                ["id"] = "message",
                ["name"] = "message",
                ["typeName"] = "String",
                ["storageDriverTypeName"] =
                    "Elsa.Workflows.Services.WorkflowStorageDriver, Elsa.Workflows.Core",
            }
        );
        yield return ($"native-values-{produced}", root);
    }
}

namespace PortProbe
{
    [Activity("PortProbe")]
    public sealed class Observe : Activity
    {
        public Input<int> Count { get; set; } = new(0);
        public Input<string?> Text { get; set; } = new((string?)null);
        public Input<string> Outcome { get; set; } = new("Done");
        public Output<int> Number { get; set; } = new();
        public Output<string?> Message { get; set; } = new();

        protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
        {
            var output = context.WorkflowExecutionContext.Output;
            var key = Id + "Visits";
            var visits = output.TryGetValue(key, out var old)
                ? Convert.ToInt32(old is JsonElement j ? j.GetInt32() : old) + 1
                : 1;
            output[key] = visits;
            output[Id + "ExecutionIds"] =
                output.GetValueOrDefault(Id + "ExecutionIds") + "," + context.Id;
            output[Id + "Count"] = Count.Get(context);
            output[Id + "Text"] = Text.GetOrDefault(context)!;
            Number.Set(context, Count.Get(context) + (Outcome.Get(context) == "increment" ? 1 : 0));
            Message.Set(context, Text.GetOrDefault(context));
            var outcome = Outcome.Get(context);
            if (outcome == "publish-cancelled")
            {
                OperationalValue<JsonElement> value = new OperationalCancelled("source", new("probe", context.Id));
                context.WorkflowExecutionContext.SetProperty("probe:operational", JsonSerializer.Serialize(value, WorkflowDesign.Json));
                output["producedCase"] = "cancelled";
                outcome = "Done";
            }
            if (outcome == "consume-cancelled")
            {
                var encoded = context.WorkflowExecutionContext.GetProperty<string>("probe:operational")!;
                var value = JsonSerializer.Deserialize<OperationalValue<JsonElement>>(encoded, WorkflowDesign.Json);
                var combined = FunctionalInputs.Resolve([
                    new("left", true, value),
                    new("right", true, new Successful<JsonElement>(JsonSerializer.SerializeToElement(42)))]);
                var propagated = await FunctionalBinding.Bind<IReadOnlyDictionary<string, JsonElement>, JsonElement>(combined.Value, _ =>
                {
                    output["unexpectedOperation"] = true;
                    throw new InvalidOperationException("Cancelled input must bypass the operation.");
                });
                if (propagated is not OperationalCancelled cancelled) throw new InvalidOperationException("Cancellation was lost.");
                output["consumedCase"] = "cancelled";
                output["originalEvidence"] = cancelled.Evidence.VisitId;
                outcome = "Done";
            }
            if (outcome == "cancel-target")
            {
                var target =
                    context.WorkflowExecutionContext.ActivityExecutionContexts.SingleOrDefault(x =>
                        x.Activity.Id == "target"
                        && x.Status != ActivityStatus.Completed
                        && x.Status != ActivityStatus.Canceled
                    );
                if (target != null)
                {
                    await target.CancelActivityAsync();
                    await target.CancelActivityAsync(); // Duplicate request must remain harmless.
                    output["targetStatus"] = target.Status.ToString();
                    output["targetTokenCancelled"] = target
                        .CancellationToken
                        .IsCancellationRequested;
                }
                outcome = "Done";
            }
            if (outcome == "alternate")
                outcome = visits % 2 == 1 ? "first" : "second";
            if (outcome == "throw")
                throw new InvalidOperationException("deliberate probe failure");
            await context.CompleteActivityWithOutcomesAsync(
                outcome == "loop"
                    ? visits < 2
                        ? "again"
                        : "Done"
                    : outcome == "increment"
                        ? "Done"
                        : outcome
            );
        }
    }
}
