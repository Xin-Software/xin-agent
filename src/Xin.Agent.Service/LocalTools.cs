using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;

namespace Xin.Agent.Service;

public sealed record CommandDefinition(string Name, string Executable, string[] Arguments, string Network, NetworkTarget[]? Targets = null);
public sealed class LocalTools
{
    private readonly Dictionary<string, CommandDefinition> commands = new(StringComparer.Ordinal);
    private readonly string workspaces;
    private readonly SemaphoreSlim slot = new(1, 1);

    public bool Contains(string name) => commands.ContainsKey(name);
    public LocalTools(string? config, string state)
    {
        if (Environment.UserName == "root") throw new InvalidOperationException("Local tools require a non-root service identity");
        workspaces = Path.Combine(state, "workspaces");
        Directory.CreateDirectory(workspaces);
        if (config == null) return;
        var entries = JsonSerializer.Deserialize<CommandDefinition[]>(Skills.ReadFile(config, 16384), JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Missing commands");
        if (entries.Length > 16) throw new InvalidDataException("Too many commands");
        var ceiling = Environment.GetEnvironmentVariable("XIN_NETWORK") ?? "none";
        if (ceiling is not ("none" or "whitelist" or "yes")) throw new InvalidDataException("Unknown host network policy");
        var allowed = (Environment.GetEnvironmentVariable("XIN_NETWORK_TARGETS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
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
            Catalog.AddResource(new Resource("command", c.Name, 1, digest, $"Named command with {c.Network} network access"));
        }
        if (entries.Length == 0) return;
        foreach (var path in new[] { "/usr/bin/bwrap", "/usr/bin/prlimit" })
            if (!File.Exists(path)) throw new InvalidDataException($"Missing required local tool {path}");
    }

    public async Task<object> AttachAsync(RunSession session, JsonElement input, CancellationToken token)
    {
        if (!session.Workspace) throw new ApiError(403, "workspace_unavailable");
        string name;
        try { name = FileName(input); } catch (InvalidDataException) { throw new ApiError(422, "invalid_file_name"); }
        var text = Fields.Text(input, "text", 8192) ?? throw new ApiError(422, "missing_text");
        if (Encoding.UTF8.GetByteCount(text) > 8192) throw new ApiError(422, "file_size_limit");
        ProtectedValues.Reject(text);
        ProtectedValues.Reject(name);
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

    public async Task<string> Invoke(string prompt, string run, RunStore store, CancellationToken ct, string? toolName = null)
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

    private async Task<string> InvokeCore(string prompt, string run, RunStore store, string call, CancellationToken ct)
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
                Fields.Object(p, "operation");
                return JsonSerializer.Serialize(Directory.EnumerateFiles(dir).Select(Path.GetFileName).Order().Take(32));
            case "read":
                Fields.Object(p, "operation", "name");
                return new UTF8Encoding(false, true).GetString(Skills.ReadFile(Path.Combine(dir, FileName(p)), 8192));
            case "write":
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
                var stdin = Fields.Text(p, "stdin", 4096) ?? "";
                if (command.Network != "none") store.LocalIntent(run, call);
                var result = await Execute(dir, command, stdin, ct);
                return result;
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

    private static async Task<string> Execute(string dir, CommandDefinition command, string input, CancellationToken ct)
    {
        var info = new ProcessStartInfo("/usr/bin/prlimit")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.Environment.Clear();
        await using var grant = command.Network == "whitelist" ? new NetworkGrant(command.Targets!) : null;
        foreach (var arg in new[] { "--as=268435456", "--cpu=5", "--fsize=1048576", "--nofile=128", "--",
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
        foreach (var arg in new[] { "--proc", "/proc", "--dev", "/dev", "--size", "4194304", "--tmpfs", "/tmp",
            "--ro-bind", dir, "/work", "--chdir", "/work", "--setenv", "PATH", "/usr/bin", "--", "/usr/bin/prlimit", "--nproc=64", "--", command.Executable })
            info.ArgumentList.Add(arg);
        foreach (var arg in command.Arguments) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("sandbox_unavailable");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        void Kill() { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }
        using var registration = deadline.Token.Register(Kill);
        async Task<byte[]> Read(Stream stream)
        {
            using var output = new MemoryStream();
            var buffer = new byte[2048];
            int n;
            while ((n = await stream.ReadAsync(buffer, deadline.Token)) != 0)
            {
                if (output.Length + n > 8192) { Kill(); throw new InvalidOperationException("command_output_limit"); }
                output.Write(buffer, 0, n);
            }
            return output.ToArray();
        }
        var stdout = Read(process.StandardOutput.BaseStream);
        var stderr = Read(process.StandardError.BaseStream);
        try
        {
            await process.StandardInput.WriteAsync(input.AsMemory(), deadline.Token);
            process.StandardInput.Close();
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(deadline.Token));
            if (process.ExitCode != 0) throw new InvalidOperationException("sandbox_command_failed");
            return new UTF8Encoding(false, true).GetString(await stdout);
        }
        finally
        {
            Kill();
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }
}

[Activity("Xin")]
public sealed class LocalTool : CodeActivity
{
    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var run = context.RootRun();
        var store = context.GetRequiredService<RunStore>();
        var result = await context.GetRequiredService<LocalTools>().Invoke(context.GetWorkflowInput<string>("prompt")!, run, store, context.CancellationToken);
        context.WorkflowExecutionContext.Output["result"] = result;
    }
}

public sealed partial class RunStore
{
    public string Workspace(string run)
    {
        lock (sync) return (string)Scalar("SELECT COALESCE(session,id) FROM runs WHERE id=$0", run)!;
    }

    public string BeginLocalCall(string run, string? toolName = null) => Write(() =>
    {
        if ((string?)Scalar("SELECT state FROM runs WHERE id=$0", run) != "running" ||
            Convert.ToInt64(Scalar("SELECT count(*) FROM journal WHERE run=$0 AND type='tool.started'", run)) >= Limits.Tools)
            throw new InvalidOperationException("tool_limit");
        var call = Guid.NewGuid().ToString("N");
        Exec("INSERT INTO local_calls VALUES($0,$1,0,0)", call, run);
        Append(run, "tool.started", new { tool = toolName });
        return call;
    });

    public void LocalIntent(string run, string call) => Write(() =>
    {
        if (Exec("UPDATE local_calls SET intent=1 WHERE run=$0 AND id=$1 AND done=0 AND intent=0 AND (SELECT state FROM runs WHERE id=$0)='running'", run, call) != 1)
            throw new InvalidOperationException("local_operation_uncertain");
        Append(run, "tool.intent");
        return 0;
    });

    public void EndLocalCall(string run, string call, bool completed) => Write(() =>
    {
        if (completed) Exec("UPDATE local_calls SET done=1 WHERE run=$0 AND id=$1", run, call);
        Append(run, completed ? "tool.completed" : "tool.failed");
        return 0;
    });

    public bool LocalUncertain(string run)
    {
        lock (sync) return Scalar("SELECT run FROM local_intents WHERE run=$0 AND done=0 UNION ALL SELECT run FROM local_calls WHERE run=$0 AND intent=1 AND done=0", run) != null;
    }
}
