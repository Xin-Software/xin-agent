using Xin.Agent.Core;
using Xin.Agent.Workflows;
using Microsoft.Extensions.Configuration;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;

namespace Xin.Agent.Tools;

public sealed record CommandDefinition(string Name, string Executable, string[] Arguments, string Network, NetworkTarget[]? Targets = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool AllowArguments = false);
public sealed class LocalTools : ILocalToolRunner
{
    private readonly Dictionary<string, CommandDefinition> commands = new(StringComparer.Ordinal);
    private readonly string workspaces;
    private readonly SemaphoreSlim slot = new(1, 1);

    internal List<IRegisteredTool> Capabilities { get; } = [];
    internal bool CommandsEnabled { get; }
    public bool Contains(string name) => commands.ContainsKey(name);
    private readonly ProtectedValues secrets;
    public LocalTools(string? path, string state, Catalog catalog, IConfiguration config)
    {
        CommandsEnabled = path != null;
        secrets = catalog.Secrets;
        if (Environment.UserName == "root") throw new InvalidOperationException("Local tools require a non-root service identity");
        workspaces = Path.Combine(state, "workspaces");
        Directory.CreateDirectory(workspaces);
        var text = new CallValue("string");
        void Add(Resource resource, string operation, CallValue output, string access, string network, params string[] fields)
        {
            var schema = new CallValue("object", fields.ToDictionary(f => f, _ => JsonSerializer.SerializeToElement("string")));
            var tool = new NativeTool(resource, schema, output, access, network, (args, run, ledger, token) =>
            {
                var payload = args.Deserialize<Dictionary<string, object?>>()!;
                payload["operation"] = operation;
                if (operation == "command") payload["command"] = resource.Id;
                return Invoke(JsonSerializer.Serialize(payload), run, ledger, token, operation == "command" ? "command:" + resource.Id : resource.Id);
            });
            Capabilities.Add(tool);
            catalog.AddResource(tool.Resource, requiresExplicitGrant: resource.Type == "command" && commands[resource.Id].AllowArguments);
        }
        Add(new("tool", "list_files", 1, "v1", "List session attachments"), "list", new("array", Items: text), "session-read", "none");
        Add(new("tool", "read_file", 1, "v1", "Read a session attachment"), "read", text, "session-read", "none", "name");
        if (CommandsEnabled)
            Add(new("tool", "write_file", 1, "v1", "Write a session attachment"), "write", text, "session-write", "none", "name", "text");
        if (path == null) return;
        var entries = JsonSerializer.Deserialize<CommandDefinition[]>(Skills.ReadFile(path, 16384), JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Missing commands");
        if (entries.Length > 16) throw new InvalidDataException("Too many commands");
        var ceiling = config["XIN_NETWORK"] ?? "none";
        if (ceiling is not ("none" or "whitelist" or "yes")) throw new InvalidDataException("Unknown host network policy");
        var allowed = (config["XIN_NETWORK_TARGETS"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
        foreach (var c in entries)
        {
            var targets = c.Targets ?? [];
            if (c.Network is not ("none" or "whitelist" or "yes") ||
                c.Network == "yes" && ceiling != "yes" ||
                c.Network == "whitelist" && (ceiling == "none" || targets.Length is 0 or > 8) ||
                c.Network != "whitelist" && targets.Length != 0 ||
                targets.Select(t => t.Name).Distinct().Count() != targets.Length ||
                targets.Select(t => t.Endpoint().ToString()).Any(t => ceiling != "yes" && !allowed.Contains(t)))
                throw new InvalidDataException("Command exceeds host network policy");
            if (c.Name.Length is 0 or > 64 || !c.Name.All(char.IsAsciiLetterOrDigit) ||
                !c.Executable.StartsWith("/usr/bin/", StringComparison.Ordinal) || Path.GetFileName(c.Executable) != c.Executable[9..] ||
                !File.Exists(c.Executable) || c.Arguments.Length > 32 || c.Arguments.Any(a => a.Length > 512))
                throw new InvalidDataException("Invalid command configuration");
            commands.Add(c.Name, c);
            var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(c)));
            Add(new("command", c.Name, 1, digest, $"Named command with {c.Network} network access"), "command", text, "session-read", c.Network, "stdin");
        }
        var flexible = commands.Values.Where(c => c.AllowArguments).ToArray();
        if (flexible.Any(c => c.Network != "none")) throw new InvalidDataException("Commands allowing caller arguments require isolated networking.");
        if (flexible.Length > 0)
        {
            var processTool = new ProcessTool(state, flexible, catalog, SandboxLimits.From(config));
            catalog.AddResource(processTool.Resource, requiresExplicitGrant: true);
            Capabilities.Add(processTool);
        }
        if (entries.Length == 0) return;
        foreach (var required in new[] { "/usr/bin/bwrap", "/usr/bin/prlimit" })
            if (!File.Exists(required)) throw new InvalidDataException($"Missing required local tool {required}");
    }

    public async Task<object> AttachAsync(RunSession session, JsonElement input, CancellationToken token)
    {
        if (!session.Workspace) throw new ApiError(403, "workspace_unavailable");
        string name;
        try { name = FileName(input); } catch (InvalidDataException) { throw new ApiError(422, "invalid_file_name"); }
        var text = Fields.Text(input, "text", 8192) ?? throw new ApiError(422, "missing_text");
        if (Encoding.UTF8.GetByteCount(text) > 8192) throw new ApiError(422, "file_size_limit");
        secrets.Reject(text);
        secrets.Reject(name);
        await slot.WaitAsync(token);
        try
        {
            var dir = Path.Combine(workspaces, session.SessionId);
            Directory.CreateDirectory(dir);
            Skills.CheckPath(dir);
            var target = Path.Combine(dir, name);
            if (File.Exists(target))
            {
                if (Encoding.UTF8.GetString(Skills.ReadFile(target, 8192)) != text) throw new ApiError(409, "file_already_exists");
            }
            else
            {
                if (Directory.EnumerateFiles(dir).Take(32).Count() == 32) throw new ApiError(429, "workspace_file_limit");
                var temp = Path.Combine(dir, "." + Guid.NewGuid().ToString("N"));
                try
                {
                    await File.WriteAllTextAsync(temp, text, token);
                    File.Move(temp, target);
                }
                finally { File.Delete(temp); }
            }
            return new { name };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new ApiError(409, "workspace_unavailable");
        }
        finally { slot.Release(); }
    }

    public async Task<string> Invoke(string prompt, string run, IToolOperations store, CancellationToken ct, string? toolName = null)
    {
        await slot.WaitAsync(ct);
        try
        {
            var call = store.BeginLocalCall(run, toolName);
            using var span = Observability.Source.StartActivity("tool.call");
            try
            {
                var result = await InvokeCore(prompt, run, store, call, ct);
                store.EndLocalCall(run, call, true);
                return result;
            }
            catch
            {
                store.EndLocalCall(run, call, false);
                throw;
            }
        }
        finally { slot.Release(); }
    }

    private async Task<string> InvokeCore(string prompt, string run, IToolOperations store, string call, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(prompt);
        var p = json.RootElement;
        var op = Fields.Text(p, "operation", 32);
        var dir = Path.Combine(workspaces, store.Workspace(run));
        Directory.CreateDirectory(dir);
        Skills.CheckPath(dir);
        switch (op)
        {
            case "list":
                store.DemandResource(run, "tool", "list_files");
                Fields.Object(p, "operation");
                return JsonSerializer.Serialize(Directory.EnumerateFiles(dir).Select(Path.GetFileName).Order().Take(32));
            case "read":
                store.DemandResource(run, "tool", "read_file");
                Fields.Object(p, "operation", "name");
                return new UTF8Encoding(false, true).GetString(Skills.ReadFile(Path.Combine(dir, FileName(p)), 8192));
            case "write":
                store.DemandResource(run, "tool", "write_file");
                Fields.Object(p, "operation", "name", "text");
                var file = Path.Combine(dir, FileName(p));
                var value = Fields.Text(p, "text", 4096) ?? throw new ApiError(422, "missing_text");
                if (Encoding.UTF8.GetByteCount(value) > 8192) throw new InvalidOperationException("file_size_limit");
                if (File.Exists(file)) Skills.CheckPath(file);
                else if (Directory.EnumerateFiles(dir).Take(32).Count() == 32) throw new InvalidOperationException("workspace_file_limit");
                var temp = Path.Combine(dir, "." + Guid.NewGuid().ToString("N"));
                store.LocalIntent(run, call);
                try
                {
                    using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        stream.Write(Encoding.UTF8.GetBytes(value));
                        stream.Flush(true);
                    }
                    File.Move(temp, file, true);
                }
                finally { File.Delete(temp); }
                return "written";
            case "command":
                Fields.Object(p, "operation", "command", "stdin");
                if (!commands.TryGetValue(Fields.Text(p, "command", 64) ?? "", out var command))
                    throw new InvalidOperationException("command_denied");
                store.DemandResource(run, "command", command.Name);
                var stdin = Fields.Text(p, "stdin", 4096) ?? "";
                if (command.Network != "none") store.LocalIntent(run, call);
                var result = await RunProcess(dir, command, stdin, ct);
                if (result.ExitCode != 0) throw new InvalidOperationException("sandbox_command_failed");
                return result.Stdout;
            default: throw new InvalidOperationException("operation_denied");
        }
    }

    private static string FileName(JsonElement p)
    {
        var name = Fields.Text(p, "name", 64);
        if (string.IsNullOrEmpty(name) || !char.IsAsciiLetterOrDigit(name[0]) || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            throw new InvalidDataException("Invalid workspace file name");
        return name;
    }

    internal sealed record ProcessObservation(int ExitCode, string Stdout, string Stderr, long DurationMs)
    {
        internal static JsonElement Schema => JsonSerializer.SerializeToElement(new { type = "object", required = new[] { "exitCode", "stdout", "stderr", "durationMs", "truncated", "artifact" }, additionalProperties = false, properties = new { exitCode = new { type = "integer" }, stdout = new { type = "string" }, stderr = new { type = "string" }, durationMs = new { type = "integer" }, truncated = new { type = "boolean" }, artifact = new { type = new[] { "string", "null" } } } });
        internal string Result(IToolOperations ledger, string run, string call)
        {
            var truncated = Stdout.Length + Stderr.Length > 1024;
            string Preview(string text) => truncated ? text[..Math.Min(512, text.Length)] : text;
            var artifact = truncated ? ledger.StoreToolArtifact(run, call, Stdout + "\n[stderr]\n" + Stderr) : null;
            return JsonSerializer.Serialize(new { ExitCode, stdout = Preview(Stdout), stderr = Preview(Stderr), DurationMs, truncated, artifact }, JsonSerializerOptions.Web);
        }
    }

    internal static async Task<ProcessObservation> RunProcess(string? dir, CommandDefinition command, string input,
        CancellationToken ct, int timeout = 8, string? script = null, int outputLimit = 8192, bool packaged = false, SandboxLimits? limits = null, string workingDirectory = ".", Action<string>? preview = null)
    {
        limits ??= new();
        var info = new ProcessStartInfo("/usr/bin/prlimit")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.Environment.Clear();
        await using var grant = command.Network == "whitelist" ? new NetworkGrant(command.Targets!) : null;
        foreach (var arg in new[] { $"--as={(long)limits.MemoryMiB * 1048576}", $"--cpu={limits.CpuSeconds}", "--fsize=1048576", "--nofile=128", "--",
            "/usr/bin/bwrap", "--unshare-all", "--unshare-user", "--disable-userns", "--die-with-parent", "--new-session", "--clearenv",
            "--ro-bind", "/usr", "/usr", "--symlink", "usr/bin", "/bin", "--symlink", "usr/lib", "/lib" })
            info.ArgumentList.Add(arg);
        if (grant != null)
            foreach (var arg in new[] { "--ro-bind", grant.DirectoryPath, "/run/xin-egress" }) info.ArgumentList.Add(arg);
        if (command.Network == "yes")
        {
            info.ArgumentList.Add("--share-net");
            foreach (var file in new[] { "/etc/resolv.conf", "/etc/hosts" })
                if (File.Exists(file))
                    foreach (var arg in new[] { "--ro-bind", file, file }) info.ArgumentList.Add(arg);
        }
        if (Directory.Exists("/usr/lib64"))
            foreach (var arg in new[] { "--symlink", "usr/lib64", "/lib64" }) info.ArgumentList.Add(arg);
        foreach (var arg in new[] { "--proc", "/proc", "--dev", "/dev", "--size", ((long)limits.TemporaryMiB * 1048576).ToString(System.Globalization.CultureInfo.InvariantCulture), "--tmpfs", "/tmp",
            "--dir", "/tool" }) info.ArgumentList.Add(arg);
        if (dir != null)
            foreach (var arg in new[] { "--ro-bind", dir, "/work" }) info.ArgumentList.Add(arg);
        if (script != null)
            foreach (var arg in new[] { "--ro-bind", script, "/tool/" + Path.GetFileName(script) }) info.ArgumentList.Add(arg);
        if (packaged) foreach (var arg in new[] { "--cap-drop", "ALL", "--remount-ro", "/" }) info.ArgumentList.Add(arg);
        foreach (var arg in new[] { "--chdir", dir == null ? "/tool" : "/work/" + workingDirectory, "--setenv", "PATH", "/usr/bin", "--", "/usr/bin/prlimit", $"--nproc={limits.Processes}", "--" })
            info.ArgumentList.Add(arg);
        // A completion trailer distinguishes sandbox setup failure from the program's exit status.
        if (packaged)
            foreach (var arg in new[] { "/bin/sh", "-c", "\"$@\"; code=$?; printf '\\nXIN_EXIT=%d\\n' \"$code\" >&2", "xin-tool" }) info.ArgumentList.Add(arg);
        info.ArgumentList.Add(command.Executable);
        foreach (var arg in command.Arguments) info.ArgumentList.Add(arg);
        var elapsed = Stopwatch.StartNew();
        using var process = Process.Start(info) ?? throw new InvalidOperationException("sandbox_unavailable");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
        void Kill() { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }
        using var registration = deadline.Token.Register(Kill);
        async Task<byte[]> Read(Stream stream, string name)
        {
            using var output = new MemoryStream();
            var buffer = new byte[2048];
            long nextPreview = 0;
            int n;
            while ((n = await stream.ReadAsync(buffer, deadline.Token)) != 0)
            {
                if (output.Length + n > outputLimit) { Kill(); throw new InvalidOperationException("command_output_limit"); }
                output.Write(buffer, 0, n);
                if (preview != null && output.Length <= 2048 && Environment.TickCount64 >= nextPreview)
                {
                    var data = output.GetBuffer();
                    var end = Array.LastIndexOf(data, (byte)10, (int)output.Length - 1, (int)output.Length);
                    if (end >= 0)
                    {
                        var text = Encoding.UTF8.GetString(data, 0, end + 1);
                        if (!text.Contains("XIN_EXIT=", StringComparison.Ordinal)) preview(name + "\n" + text);
                        nextPreview = Environment.TickCount64 + 100;
                    }
                }
            }
            return output.ToArray();
        }
        var stdout = Read(process.StandardOutput.BaseStream, "stdout");
        var stderr = Read(process.StandardError.BaseStream, "stderr");
        try
        {
            await process.StandardInput.WriteAsync(input.AsMemory(), deadline.Token);
            process.StandardInput.Close();
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(deadline.Token));
            var encoding = new UTF8Encoding(false, true);
            var errors = encoding.GetString(await stderr);
            var code = process.ExitCode;
            if (packaged)
            {
                var marker = errors.LastIndexOf("\nXIN_EXIT=", StringComparison.Ordinal);
                if (code != 0 || marker < 0 || !int.TryParse(errors[(marker + 10)..].TrimEnd(), out code))
                    throw new InvalidOperationException("sandbox_command_failed");
                errors = errors[..marker];
            }
            return new(code, encoding.GetString(await stdout), errors, elapsed.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("command_timeout");
        }
        finally
        {
            Kill();
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }
}

[Activity("Xin")]
[Elsa.Workflows.Activities.Flowchart.Attributes.FlowNode("Done")]
public sealed class LocalTool : ModuleActivity<string, string>
{
    protected override async ValueTask<(string Result, string Outcome)> Evaluate(ActivityExecutionContext context, string input)
    {
        var run = context.ExecutionRunId();
        var store = context.GetRequiredService<IToolOperations>();
        var result = await context.GetRequiredService<LocalTools>().Invoke(input, run, store, OperationTokens.Token(context));
        return (result, "Done");
    }
}
