using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Tomlyn;
using Xin.Agent.Core;

namespace Xin.Agent.Tools;

// The installed snapshot contains only declarative metadata and the explicitly listed entry file.
public sealed record ToolSnapshot(byte[] Manifest, byte[]? Script, string? ExecutableDigest,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CallValue? PinnedInput = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CallValue? PinnedOutput = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? TypeDependencies = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int ContractVersion = 0);
public sealed class ToolPackage : GovernedTool
{
    private sealed record Identity(string Name, string Description, string Version, string Category = "general");
    private sealed record Execution(string Executable, string[] Arguments, string Protocol, int TimeoutSeconds = 8, string? Script = null, string? StdinField = null);
    private sealed record Permissions(string Workspace, string Network, bool Approval = false);
    private sealed record Manifest(int SchemaVersion, Identity Tool, Execution Execution, Permissions Permissions, CallValue Input, CallValue? Output);
    private readonly Manifest manifest;
    private readonly byte[]? script;
    private readonly string? executableDigest;
    private readonly string? entryFile;
    private readonly string? state;
    private readonly SandboxLimits limits;
    protected override bool EnforceContract { get; }
    protected override CallValue Input => manifest.Input;
    public override ToolDescriptor Descriptor { get; }
    public override Resource Resource { get; }
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private static Manifest Parse(byte[] bytes)
    {
        if (bytes.Length > 16384) throw new InvalidDataException("Manifest exceeds 16 KiB.");
        var document = Toml.Parse(new UTF8Encoding(false, true).GetString(bytes));
        if (document.HasErrors) throw new InvalidDataException($"Invalid tool TOML at {document.Diagnostics.First().Span.Start}.");
        try
        {
            return JsonSerializer.SerializeToElement(document.ToModel()).Deserialize<Manifest>(Options)
                ?? throw new InvalidDataException("Missing tool manifest.");
        }
        catch (JsonException error) { throw new InvalidDataException($"Invalid tool manifest field {error.Path}."); }
    }

    public static ToolSnapshot ReadPackage(string directory) =>
        CreateSnapshot(ContainedFile.Read(directory, "tool.toml", 16384), file => ContainedFile.Read(directory, file, 65536));

    public static ToolSnapshot FromUpload(byte[] manifest, string? filename, byte[]? implementation)
    {
        var snapshot = CreateSnapshot(manifest, file => file == filename && implementation != null
            ? implementation : throw new InvalidDataException($"Select the implementation file named {file}."));
        if (snapshot.Script == null && (filename != null || implementation != null))
            throw new InvalidDataException("This manifest does not declare an implementation file.");
        return snapshot;
    }

    public static ToolSnapshot Pin(ToolSnapshot snapshot, IReadOnlyList<TypeRevision> types)
    {
        var manifest = Parse(snapshot.Manifest);
        var definitions = NamedTypes.Definitions(types);
        var dependencies = NamedTypes.Dependencies(types, new[] { manifest.Input?.Contract, manifest.Output?.Contract }.OfType<JsonElement>());
        return snapshot with
        {
            TypeDependencies = dependencies.Length == 0 ? null : dependencies,
            PinnedInput = manifest.Input?.Contract != null ? manifest.Input.Pin(definitions) : null,
            PinnedOutput = manifest.Output?.Contract != null ? manifest.Output.Pin(definitions) : null
        };
    }

    private static ToolSnapshot CreateSnapshot(byte[] bytes, Func<string, byte[]> read)
    {
        var exec = Parse(bytes).Execution ?? throw new InvalidDataException("Missing execution table.");
        var file = EntryFile(exec);
        var digest = exec.Executable.StartsWith("./", StringComparison.Ordinal) ? null : SystemDigest(exec.Executable);
        return new(bytes, file == null ? null : read(file), digest, ContractVersion: 2);
    }

    private static string? EntryFile(Execution exec)
    {
        if (string.IsNullOrEmpty(exec.Executable)) throw new InvalidDataException("Missing execution.executable.");
        var local = exec.Executable.StartsWith("./", StringComparison.Ordinal);
        var file = local ? exec.Executable[2..] : exec.Script;
        if (local && exec.Script != null || file != null && !ValidFile(file))
            throw new InvalidDataException("Use one plain package filename as script or ./executable.");
        return file;
    }

    internal static string SystemDigest(string executable)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var path = "/usr/bin/" + executable;
        if (!ValidFile(executable) || !File.Exists(path) || !File.GetUnixFileMode(path).HasFlag(UnixFileMode.OtherExecute))
            throw new InvalidDataException("Required executable is unavailable in /usr/bin.");
        using var source = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(source));
    }

    private static bool ValidFile(string value) => Regex.IsMatch(value, @"\A[a-zA-Z0-9][a-zA-Z0-9_.-]{0,63}\z");
    public ToolPackage(ToolSnapshot snapshot, ProtectedValues secrets, SemaphoreSlim slot, string? state = null, SandboxLimits? sandbox = null) : base(secrets, slot)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        if (snapshot.ContractVersion is not (0 or 2)) throw new InvalidDataException("Unsupported tool contract version.");
        EnforceContract = snapshot.ContractVersion == 2;
        this.state = state;
        limits = sandbox ?? new();
        manifest = Parse(snapshot.Manifest);
        manifest = manifest with { Input = snapshot.PinnedInput ?? manifest.Input, Output = snapshot.PinnedOutput ?? manifest.Output };
        var (schema, tool, exec, permissions, input, output) = manifest;
        if (schema != 1 || tool == null || exec == null || permissions is not { Workspace: "none" or "read", Network: "none" } ||
            input == null || !input.ObjectParameters() || tool.Name == null || !Regex.IsMatch(tool.Name, @"\A[a-z][a-z0-9_]{0,47}\z") ||
            tool.Version == null || !ValidFile(tool.Version) || string.IsNullOrWhiteSpace(tool.Description) || tool.Description.Length > 512 ||
            string.IsNullOrWhiteSpace(tool.Category) || tool.Category.Length > 64)
            throw new InvalidDataException("Invalid schema version, tool identity, permissions or input contract.");
        if (exec.Protocol is not ("command" or "json-stdio") || exec.TimeoutSeconds is < 1 or > 30 ||
            exec.Arguments is not { Length: <= 32 } || exec.Arguments.Any(a => a == null || a.Length > 512 || a.Contains('\0')) ||
            string.IsNullOrEmpty(exec.Executable))
            throw new InvalidDataException("Invalid protocol, timeout, arguments or missing /usr/bin executable.");
        entryFile = EntryFile(exec);
        executableDigest = snapshot.ExecutableDigest;
        if ((exec.Executable.StartsWith("./", StringComparison.Ordinal) ? null : SystemDigest(exec.Executable)) != executableDigest)
            throw new InvalidDataException("Installed executable changed. Validate and register a new tool revision.");
        if ((entryFile == null) != (snapshot.Script == null) || snapshot.Script?.Length > 65536)
            throw new InvalidDataException("Invalid package script.");
        input.CheckSchema();
        if (exec.StdinField != null && (exec.Protocol != "command" || !input.Exposes(exec.StdinField) || exec.StdinField.Contains('.')))
            throw new InvalidDataException("stdin_field must name a declared command input.");
        var positional = false;
        foreach (var argument in exec.Arguments)
        {
            if (argument == "--") positional = true;
            if (argument.StartsWith('$') && (!positional || !input.Exposes(argument[1..]) || argument.Contains('.')))
                throw new InvalidDataException("Mapped arguments require a declared field and the executable's -- end-of-options delimiter.");
        }
        if (exec.Protocol == "json-stdio" && output == null || exec.Protocol == "command" && output != null)
            throw new InvalidDataException("Declare output for json-stdio. Command results use the platform contract.");
        output?.CheckSchema();
        script = snapshot.Script?.ToArray();
        Descriptor = new(tool.Name, tool.Version, tool.Category, "external-process", input.ToolParameters(),
            output == null ? LocalTools.ProcessObservation.Schema : JsonSerializer.SerializeToElement(output.Schema()), exec.Protocol, permissions.Workspace, permissions.Network, exec.TimeoutSeconds, permissions.Approval, snapshot.ContractVersion);
        var revision = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(snapshot)));
        Resource = new("tool", tool.Name, 1, revision, tool.Description) { Capabilities = Descriptor };
    }

    protected override async Task<string> Dispatch(JsonElement arguments, string run, IToolOperations ledger, string call, CancellationToken cancellation)
    {
        var exec = manifest.Execution;
        var argv = exec.Arguments.Select(a => a.StartsWith('$') ? arguments.GetProperty(a[1..]).ToString() : a == exec.Script ? "/tool/" + a : a).ToArray();
        var stdin = exec.StdinField == null ? arguments.GetRawText() : arguments.GetProperty(exec.StdinField).ToString();
        if (executableDigest != null && SystemDigest(exec.Executable) != executableDigest)
            throw new InvalidDataException("tool_runtime_revision_changed");
        var command = new CommandDefinition(Descriptor.Name, executableDigest == null ? "/tool/" + entryFile : "/usr/bin/" + exec.Executable, argv, "none");
        var temp = Directory.CreateTempSubdirectory("xin-tool-");
        string result;
        try
        {
            var scriptPath = entryFile == null ? null : Path.Combine(temp.FullName, entryFile);
            if (scriptPath != null) await File.WriteAllBytesAsync(scriptPath, script!, cancellation);
            if (scriptPath != null && executableDigest == null && OperatingSystem.IsLinux())
                File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            string? workspace = null;
            if (manifest.Permissions.Workspace == "read")
            {
                var selected = ledger.SelectedWorkspace(run, false);
                workspace = Path.Combine(temp.FullName, ".work");
                ContainedFile.CopyTree(Path.Combine(WorkspaceTools.Root(state!), selected), workspace, cancellation);
            }
            long sequence = 0;
            var observed = await LocalTools.RunProcess(workspace, command, stdin, cancellation, exec.TimeoutSeconds, scriptPath, exec.Protocol == "command" ? 32768 : 8192, packaged: true, limits: limits, preview: exec.Protocol == "command"
                ? text => ledger.Previews.Update(run, call, Interlocked.Increment(ref sequence), text, process: true) : null);
            if (exec.Protocol == "command")
                result = observed.Result(ledger, run, call);
            else
            {
                if (observed.Stderr.Length > 0) ledger.StoreToolArtifact(run, call, observed.Stderr);
                if (observed.ExitCode != 0) throw new InvalidDataException("tool_process_failed");
                // Strict packages validate JSON and the pinned schema at the governed result boundary.
                if (EnforceContract) return observed.Stdout.Trim(' ', '\t', '\r', '\n');
                using var json = JsonDocument.Parse(observed.Stdout);
                if (manifest.Output!.Type == "string" && json.RootElement.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("tool_output_type");
                manifest.Output.Validate(manifest.Output.Type == "string" ? json.RootElement.GetString()! : observed.Stdout);
                result = json.RootElement.GetRawText();
            }
        }
        finally { ledger.Previews.Clear(run, call); temp.Delete(true); }
        return result;
    }
}
