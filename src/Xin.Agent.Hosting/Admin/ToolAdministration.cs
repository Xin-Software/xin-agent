using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xin.Agent.Core;
using Xin.Agent.Tools;

namespace Xin.Agent.Hosting;

internal static partial class Administration
{
    private static async Task<int> TestTool(string address, string token, string tool, string? workspace)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.Authorization = new("Bearer", token);
        var buffer = new char[8193];
        var length = await Console.In.ReadBlockAsync(buffer, 0, buffer.Length);
        var prompt = new string(buffer, 0, length);
        if (Encoding.UTF8.GetByteCount(prompt) > 8192) throw new InvalidDataException("Test input exceeds 8192 bytes.");
        using var input = JsonDocument.Parse(prompt);
        if (input.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Supply a JSON object on stdin.");
        async Task<JsonElement> Post(string path, object body)
        {
            using var reply = await http.PostAsJsonAsync(path, body);
            if (!reply.IsSuccessStatusCode) throw new InvalidDataException($"Server rejected the tool test ({(int)reply.StatusCode}). Check registration, grants and workspace selection.");
            return await reply.Content.ReadFromJsonAsync<JsonElement>();
        }
        var options = new Dictionary<string, string> { ["tool"] = tool };
        if (workspace != null) options["workspaceId"] = workspace;
        var test = await Post("/v1/workflows/manage/tool-test-session", options);
        var run = await Post("/v1/runs", new { sessionId = test.GetProperty("sessionId").GetString(), input = new { value = input.RootElement }, idempotencyKey = Guid.NewGuid().ToString("N") });
        var id = run.GetProperty("runId").GetString();
        Console.WriteLine($"Test execution {id}");
        for (var i = 0; i < 240; i++)
        {
            var current = await http.GetFromJsonAsync<JsonElement>("/v1/runs/" + id);
            var status = current.GetProperty("state").GetString();
            if (status == "completed")
            {
                var result = current.GetProperty("result");
                Console.WriteLine(result.ValueKind == JsonValueKind.String ? result.GetString() : result.GetRawText());
                return 0;
            }
            if (status == "suspended") { Console.WriteLine("Awaiting a response. Open Requests with operator access."); return 0; }
            if (status is not ("queued" or "running" or "resuming")) throw new InvalidDataException($"Execution {status}. Inspect {id} in Executions.");
            await Task.Delay(250);
        }
        throw new InvalidDataException($"Execution is still active. Inspect {id} in Executions.");
    }

    private static int CreateWorkspace(InstallPaths paths, string name)
    {
        if (!WorkspaceTools.ValidName(name)) throw new InvalidDataException("Use a short lowercase workspace identifier.");
        var root = WorkspaceTools.Root(paths.Data);
        PrivateFiles.DirectoryAt(root);
        using var held = PrivateFiles.Lock(Path.Combine(root, ".lock"));
        var marker = Path.Combine(root, name + ".workspace");
        if (!PrivateFiles.Check(marker) && Directory.EnumerateFiles(root, "*.workspace").Count() >= WorkspaceTools.MaximumRoots)
            throw new InvalidDataException("Workspace limit reached.");
        var directory = Path.Combine(root, name);
        PrivateFiles.DirectoryAt(directory);
        if (!File.Exists(marker)) PrivateFiles.Write(marker, Encoding.ASCII.GetBytes(Guid.NewGuid().ToString("N")));
        Console.WriteLine($"Workspace directory: {directory}. Configure workspace/{name} and tool grants, then restart.");
        return 0;
    }

    internal static void SaveTool(string state, ToolPackage tool, ToolSnapshot snapshot, bool replace)
    {
        var directory = ToolRegistry.DirectoryPath(state);
        PrivateFiles.DirectoryAt(directory);
        using var held = PrivateFiles.Lock(Path.Combine(directory, ".lock"));
        var active = Path.Combine(directory, tool.Resource.Id + ".active");
        if (PrivateFiles.Check(active) && File.ReadAllText(active) != tool.Resource.Revision && !replace)
            throw new InvalidDataException("A different revision is active. Use the server CLI with --replace to change it.");
        if (!File.Exists(active) && Directory.EnumerateFiles(directory, "*.active").Count() >= ToolRegistry.MaximumTools)
            throw new InvalidDataException("Active tool limit reached.");
        var snapshotPath = Path.Combine(directory, tool.Resource.Revision + ".json");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot);
        if (bytes.Length > 256 * 1024) throw new InvalidDataException("Resolved tool package exceeds snapshot capacity.");
        if (!PrivateFiles.Check(snapshotPath))
        {
            if (Directory.EnumerateFiles(directory, "*.json").Take(512).Count() >= 512)
                throw new InvalidDataException("Tool snapshot capacity reached. Archive inactive snapshots before registering more.");
            PrivateFiles.Write(snapshotPath, bytes);
        }
        else if (!Skills.ReadFile(snapshotPath, bytes.Length).SequenceEqual(bytes))
            throw new InvalidDataException("Existing revision has different content.");
        PrivateFiles.Write(active, Encoding.ASCII.GetBytes(tool.Resource.Revision));
    }

    private static int ManageTools(InstallPaths paths, string[] args)
    {
        if (args is ["tools", "validate" or "register", _] or ["tools", "register", _, "--replace"])
        {
            var source = args[2];
            using var typesLock = PrivateFiles.Lock(Path.Combine(paths.Data, ".types.lock"));
            var snapshot = ToolPackage.Pin(ToolPackage.ReadPackage(Path.GetFullPath(source)), new TypeAdministration(paths.Data, new()).Read());
            using var slot = new SemaphoreSlim(1);
            var tool = new ToolPackage(snapshot, new(), slot);
            if (args[1] == "register")
            {
                SaveTool(paths.Data, tool, snapshot, args.Length == 4);
                Console.WriteLine("Registered. Restart the service to activate.");
            }
            Console.WriteLine($"{tool.Resource.Id} {tool.Descriptor.Version} {tool.Resource.Revision}");
            return 0;
        }
        if (args is ["tools", "list"] or ["tools", "show", _])
        {
            var tools = ToolRegistry.Load(paths.Data, new()).ToArray();
            if (args.Length == 3)
            {
                var tool = tools.SingleOrDefault(t => t.Resource.Id == args[2]) ?? throw new InvalidDataException("Unknown tool.");
                Console.WriteLine(JsonSerializer.Serialize(tool.Resource, JsonSerializerOptions.Web));
            }
            else foreach (var tool in tools) Console.WriteLine($"{tool.Resource.Id} {tool.Descriptor.Version}  {tool.Resource.Description}");
            return 0;
        }
        if (args is ["tools", "retire", var name] && System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[a-z][a-z0-9_]{0,47}\z"))
        {
            var directory = ToolRegistry.DirectoryPath(paths.Data);
            PrivateFiles.DirectoryAt(directory);
            using var held = PrivateFiles.Lock(Path.Combine(directory, ".lock"));
            var active = Path.Combine(directory, name + ".active");
            if (!PrivateFiles.Check(active)) throw new InvalidDataException("Unknown tool.");
            File.Delete(active);
            Console.WriteLine("Retired. Restart the service to apply.");
            return 0;
        }
        throw new InvalidDataException("Use tools list, show NAME, validate PATH, register PATH or retire NAME.");
    }
}
