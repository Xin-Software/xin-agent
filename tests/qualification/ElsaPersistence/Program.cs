using Elsa.Common.Models;
using Elsa.Extensions;
using Elsa.Persistence.Dapper.Extensions;
using Elsa.Persistence.Dapper.Services;
using FluentMigrator.Runner;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Models;
using Elsa.Workflows.Management.Filters;
using Xin.Agent.Hosting;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Messages;
using Microsoft.Data.Sqlite;
using Qualification;

if (args is not [("start" or "resume" or "finish"), var stateDirectory])
{
    Console.Error.WriteLine("Usage: ElsaPersistence start|resume|finish STATE_DIRECTORY");
    return 2;
}

var database = Path.GetFullPath(Path.Combine(stateDirectory, "elsa.db"));
if (args[0] == "start" && Directory.Exists(stateDirectory) && Directory.EnumerateFileSystemEntries(stateDirectory).Any())
{
    Console.Error.WriteLine("Start requires an empty qualification directory.");
    return 2;
}
if (args[0] != "start" && !File.Exists(database))
{
    Console.Error.WriteLine("No qualification database to resume.");
    return 2;
}

Directory.CreateDirectory(stateDirectory);
var connection = new SqliteConnectionStringBuilder
{
    DataSource = database
}.ToString();
var builder = Host.CreateApplicationBuilder();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.Configure<Elsa.Common.Serialization.SerializationTypeOptions>(options => options.AddTypeAlias<ResourceReference>("ResourceReference"));
builder.Services.AddElsa(elsa =>
{
    elsa.AddTypeAlias<ResourceReference>("ResourceReference");
    elsa.AddActivity<SelectResource>();
    elsa.AddActivity<ReadResource>();
    elsa.UseDapper(store =>
    {
        store.DbConnectionProvider = _ => new SqliteDbConnectionProvider(connection);
        store.UseMigrations(runner => runner.AddSQLite().WithGlobalConnectionString(connection)
            .ScanIn(typeof(Elsa.Persistence.Dapper.Migrations.Management.Initial).Assembly, typeof(WorkflowParentIndex).Assembly).For.Migrations());
    });
    elsa.UseWorkflowManagement(management => management.UseDapper());
    elsa.UseWorkflowRuntime(runtime => runtime.UseDapper());
});

using var host = builder.Build();
await host.StartAsync();
try
{
    using var scope = host.Services.CreateScope();
    var services = scope.ServiceProvider;
    var runtime = services.GetRequiredService<IWorkflowRuntime>();
    var gate = await runtime.CreateClientAsync("qualification-gate-instance");
    var parallel = await runtime.CreateClientAsync("qualification-parallel-instance");
    var draft = await runtime.CreateClientAsync("qualification-draft-instance");
    switch (args[0])
    {
        case "start":
            var gateVersion = await PublishAsync("gate");
            await RunAsync(gate, WorkflowDefinitionHandle.ByDefinitionVersionId(gateVersion), WorkflowSubStatus.Suspended, ["gate-root"]);
            var versionOne = WorkflowDefinitionHandle.ByDefinitionVersionId(await PublishAsync("parallel-v1"));
            string[] branchGates = ["left-gate", "right-gate"];
            await RunAsync(parallel, versionOne, WorkflowSubStatus.Suspended, branchGates, "review", parentId: "qualification-gate-instance");
            await RunAsync(draft, versionOne, WorkflowSubStatus.Suspended, branchGates, "draft");
            await RunAsync(await runtime.CreateClientAsync(), versionOne, WorkflowSubStatus.Faulted, [], "missing");
            var versionTwo = await PublishAsync("parallel-v2");
            var latest = await runtime.CreateClientAsync();
            await RunAsync(latest, WorkflowDefinitionHandle.ByDefinitionId("parallel", VersionOptions.Published), WorkflowSubStatus.Finished);
            CheckVersion((await latest.ExportStateAsync()).DefinitionVersionId, versionTwo);
            break;
        case "resume":
            await ResumeAsync(gate, "gate-v1", "gate-root", WorkflowSubStatus.Finished);
            await ResumeAsync(parallel, "parallel-v1", "right-gate", WorkflowSubStatus.Suspended, "left-gate");
            await ResumeAsync(draft, "parallel-v1", "left-gate", WorkflowSubStatus.Suspended, "right-gate");
            break;
        case "finish":
            await ResumeAsync(parallel, "parallel-v1", "left-gate", WorkflowSubStatus.Finished);
            await ResumeAsync(draft, "parallel-v1", "right-gate", WorkflowSubStatus.Finished);
            await CheckResourceAsync(parallel, new ResourceReference("prompt", "review-instructions", 1, "rev-7"));
            await CheckResourceAsync(draft, new ResourceReference("prompt", "draft-instructions", 1, "rev-3"));
            break;
    }

    var store = services.GetRequiredService<IWorkflowInstanceStore>();
    var children = await store.FindManyAsync(new WorkflowInstanceFilter { ParentWorkflowInstanceIds = ["qualification-gate-instance"] });
    var child = children.Single();
    if (child.Id != "qualification-parallel-instance" || child.WorkflowState.ParentWorkflowInstanceId != "qualification-gate-instance")
        throw new InvalidDataException("Native parent filter did not return the pinned child.");

    async Task<string> PublishAsync(string name)
    {
        var serializer = services.GetRequiredService<IActivitySerializer>();
        var importer = services.GetRequiredService<IWorkflowDefinitionImporter>();
        var path = Path.Combine(AppContext.BaseDirectory, "Definitions", name + ".json");
        var model = serializer.Deserialize<WorkflowDefinitionModel>(await File.ReadAllTextAsync(path));
        var imported = await importer.ImportAsync(new SaveWorkflowDefinitionRequest { Model = model, Publish = true });
        if (!imported.Succeeded)
            throw new InvalidOperationException($"Could not import {name}: {string.Join(", ", imported.ValidationErrors)}");
        return imported.WorkflowDefinition.Id;
    }
}
finally
{
    await host.StopAsync();
}
return 0;

static async Task RunAsync(IWorkflowClient client, WorkflowDefinitionHandle definition, WorkflowSubStatus expected,
    string[]? bookmarks = null, string? alias = null, string? parentId = null)
{
    var request = new CreateAndRunWorkflowInstanceRequest { WorkflowDefinitionHandle = definition, ParentId = parentId };
    if (alias != null)
        request.Input = new Dictionary<string, object> { ["alias"] = alias };
    var result = await client.CreateAndRunInstanceAsync(request);
    CheckState(result.SubStatus, result.Bookmarks, expected, bookmarks ?? []);
}

static async Task ResumeAsync(IWorkflowClient client, string version, string activity, WorkflowSubStatus expected, params string[] remaining)
{
    var state = await client.ExportStateAsync();
    CheckVersion(state.DefinitionVersionId, version);
    CheckState(state.SubStatus, state.Bookmarks, WorkflowSubStatus.Suspended, [activity, .. remaining]);
    var bookmark = state.Bookmarks.Single(b => b.ActivityId == activity);
    var result = await client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = bookmark.Id });
    CheckState(result.SubStatus, result.Bookmarks, expected, remaining);
    CheckVersion((await client.ExportStateAsync()).DefinitionVersionId, version);
}

static void CheckState(WorkflowSubStatus observed, IEnumerable<Bookmark> bookmarks, WorkflowSubStatus expected, string[] activities)
{
    var actual = bookmarks.Select(b => b.ActivityId).Order(StringComparer.Ordinal).ToArray();
    if (observed != expected || !actual.SequenceEqual(activities.Order(StringComparer.Ordinal)))
        throw new InvalidOperationException($"Expected {expected} [{string.Join(", ", activities)}], observed {observed} [{string.Join(", ", actual)}]");
    Console.WriteLine($"{observed}, bookmarks=[{string.Join(", ", actual)}]");
}

static void CheckVersion(string observed, string expected)
{
    if (observed != expected)
        throw new InvalidOperationException($"Expected definition version {expected}, observed {observed}");
}

static async Task CheckResourceAsync(IWorkflowClient client, ResourceReference expected)
{
    var output = (await client.ExportStateAsync()).Output["resource"];
    if (output is not ResourceReference resource || resource != expected)
        throw new InvalidOperationException($"Expected {expected}, observed {output}");
    Console.WriteLine($"Restored {resource.Id} at {resource.Revision}");
}
