using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xin.Agent.Core;

namespace Xin.Agent.Tools;

public sealed class WorkspaceTools
{
    public const int MaximumRoots = 16;
    public static bool ValidName(string name) => Regex.IsMatch(name, @"\A[a-z][a-z0-9_-]{0,47}\z");
    public static string Root(string state) => Path.Combine(state, "environments");

    internal static IEnumerable<IRegisteredTool> Load(string state, Catalog catalog)
    {
        var root = Root(state);
        if (!Directory.Exists(root)) yield break;
        Skills.CheckPath(root);
        var markers = Directory.EnumerateFiles(root, "*.workspace").Take(MaximumRoots + 1).ToArray();
        if (markers.Length > MaximumRoots) throw new InvalidDataException("Workspace limit exceeded.");
        var roots = new Dictionary<string, string>();
        foreach (var marker in markers)
        {
            var name = Path.GetFileNameWithoutExtension(marker);
            var revision = Encoding.ASCII.GetString(ContainedFile.Read(root, Path.GetFileName(marker), 32));
            if (!ValidName(name) || !Guid.TryParseExact(revision, "N", out _)) throw new InvalidDataException("Invalid workspace registration.");
            var directory = Path.Combine(root, name);
            using var check = ContainedFile.DirectoryHandle(directory, ".");
            roots.Add(name, directory);
            catalog.AddResource(new("workspace", name, 1, revision, "Read the selected workspace tree"), true);
            catalog.AddResource(new("workspace-write", name, 1, revision, "Create files in the selected workspace"), true);
        }
        if (roots.Count == 0) yield break;
        var slot = new SemaphoreSlim(1, 1);
        WorkspaceTool Tool(string name, string description, bool write, object properties, object result,
            Func<string, JsonElement, Action<int>, CancellationToken, object> invoke) =>
            new(name, description, write, properties, result, roots, catalog.Secrets, slot, invoke);

        yield return Tool("workspace_list", "List up to 64 entries in a workspace-relative directory. Use . for the root.", false,
            new { path = "string" }, new { entries = new { type = "array", items = new { type = "string" } }, truncated = "boolean" },
            (rootPath, args, _, _) =>
            {
                using var directory = ContainedFile.DirectoryHandle(rootPath, args.GetProperty("path").GetString()!);
                var names = Directory.EnumerateFileSystemEntries(ContainedFile.ProcPath(directory)).Take(65).Select(Path.GetFileName).ToArray();
                GC.KeepAlive(directory);
                return new { entries = names.Take(64).Order(StringComparer.Ordinal), truncated = names.Length > 64 };
            });
        yield return Tool("workspace_read", "Read numbered lines of a UTF-8 text file. Start at line 1 and request up to 64 lines.", false,
            new { path = "string", start = "number", count = "number" }, new { text = "string", content = "string", truncated = "boolean" },
            (rootPath, args, _, _) =>
            {
                var start = args.GetProperty("start").GetInt32();
                var count = args.GetProperty("count").GetInt32();
                if (start < 1 || count is < 1 or > 64) throw new InvalidDataException("invalid_line_range");
                using var reader = new StringReader(new UTF8Encoding(false, true).GetString(
                    ContainedFile.Read(rootPath, args.GetProperty("path").GetString()!, 1024 * 1024)));
                for (var i = 1; i < start && reader.ReadLine() != null; i++) { }
                var text = new StringBuilder();
                var content = new StringBuilder();
                for (var i = 0; i < count && reader.ReadLine() is { } line; i++)
                {
                    if (text.Length + line.Length > 2048) return new { text = text.ToString(), content = content.ToString(), truncated = true };
                    content.AppendLine(line);
                    text.Append(start + i).Append(": ").AppendLine(line);
                }
                return new { text = text.ToString(), content = content.ToString(), truncated = reader.Peek() >= 0 };
            });
        yield return Tool("workspace_search", "Find literal text in workspace files. Returns up to 24 matching lines.", false,
            new { query = "string" }, new { matches = new { type = "array", items = new { type = "string" } }, truncated = "boolean" },
            (rootPath, args, _, ct) =>
            {
                var query = args.GetProperty("query").GetString()!;
                if (query.Length is 0 or > 256) throw new InvalidDataException("invalid_search");
                var matches = new List<string>();
                var remaining = 4 * 1024 * 1024;
                foreach (var entry in ContainedFile.Walk(rootPath, ct).Where(e => !e.Directory))
                {
                    var bytes = ContainedFile.Read(rootPath, entry.Path, Math.Min(remaining, 1024 * 1024));
                    remaining -= bytes.Length;
                    if (bytes.Contains((byte)0)) continue;
                    using var reader = new StringReader(Encoding.UTF8.GetString(bytes));
                    for (int line = 1; reader.ReadLine() is { } content; line++)
                    {
                        var index = content.IndexOf(query, StringComparison.Ordinal);
                        if (index < 0) continue;
                        if (matches.Count == 24) return new { matches, truncated = true };
                        matches.Add($"{entry.Path}:{line}: {content.Substring(index, Math.Min(content.Length - index, 100))}");
                    }
                }
                return new { matches, truncated = false };
            });
        yield return Tool("workspace_create", "Create a new UTF-8 file. The parent directory must exist.", true,
            new { path = "string", text = "string" }, new { path = "string" },
            (rootPath, args, intent, ct) => Write(rootPath, args, intent, ct, false));
        yield return Tool("workspace_patch", "Replace one exact, unique text occurrence in a managed workspace file.", true,
            new { path = "string", expected = "string", replacement = "string" }, new { path = "string" },
            (rootPath, args, intent, ct) => Write(rootPath, args, intent, ct, true));
    }

    private static object Write(string rootPath, JsonElement args, Action<int> intent, CancellationToken ct, bool patch)
    {
        var path = args.GetProperty("path").GetString()!;
        ContainedFile.Validate(path);
        var parent = Path.GetDirectoryName(path);
        using var dir = ContainedFile.DirectoryHandle(rootPath, string.IsNullOrEmpty(parent) ? "." : parent);
        var directory = ContainedFile.ProcPath(dir);
        var destination = Path.Combine(directory, Path.GetFileName(path));
        var temporary = Path.Combine(directory, ".xin-" + Guid.NewGuid().ToString("N"));
        byte[] bytes;
        UnixFileMode? mode = null;
        if (patch)
        {
            var original = new UTF8Encoding(false, true).GetString(ContainedFile.Read(rootPath, path, 8192));
            var expected = args.GetProperty("expected").GetString()!;
            var pos = original.IndexOf(expected, StringComparison.Ordinal);
            if (expected.Length == 0 || pos < 0 || original.LastIndexOf(expected, StringComparison.Ordinal) != pos)
                throw new InvalidDataException("workspace_patch_conflict");
            bytes = Encoding.UTF8.GetBytes(original[..pos] + args.GetProperty("replacement").GetString() + original[(pos + expected.Length)..]);
            mode = OperatingSystem.IsLinux() ? File.GetUnixFileMode(destination) & (UnixFileMode)0x1ff : throw new PlatformNotSupportedException();
        }
        else
        {
            if (File.Exists(destination)) throw new IOException("File already exists.");
            bytes = Encoding.UTF8.GetBytes(args.GetProperty("text").GetString()!);
        }
        ct.ThrowIfCancellationRequested();
        intent(bytes.Length);
        using var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            stream.Write(bytes);
            if (OperatingSystem.IsLinux() && mode.HasValue) File.SetUnixFileMode(stream.SafeFileHandle, mode.Value);
            stream.Flush(true);
            File.Move(temporary, destination, patch);
        }
        finally { File.Delete(temporary); }
        GC.KeepAlive(dir);
        return new { path };
    }

    private sealed class WorkspaceTool : GovernedTool
    {
        protected override CallValue Input { get; }
        private readonly CallValue output;
        private readonly Dictionary<string, string> roots;
        private readonly bool write;
        private readonly Func<string, JsonElement, Action<int>, CancellationToken, object> invoke;
        public override ToolDescriptor Descriptor { get; }
        public override Resource Resource { get; }

        internal WorkspaceTool(string name, string description, bool write, object properties, object result, Dictionary<string, string> roots,
            ProtectedValues secrets, SemaphoreSlim slot, Func<string, JsonElement, Action<int>, CancellationToken, object> invoke) : base(secrets, slot)
        {
            this.roots = roots;
            this.write = write;
            this.invoke = invoke;
            CallValue Contract(object fields) => new("object", JsonSerializer.SerializeToElement(fields).Deserialize<Dictionary<string, JsonElement>>());
            Input = Contract(properties);
            output = Contract(result);
            Descriptor = new(name, "1", "filesystem", "native", Input.ToolParameters(), JsonSerializer.SerializeToElement(output.Schema()),
                "native", write ? "write" : "read", "none", 0);
            Resource = new("tool", name, 1, "v1", description) { Capabilities = Descriptor };
        }

        protected override Task<string> Dispatch(JsonElement arguments, string run, IToolOperations ledger, string call, CancellationToken cancellation)
        {
            var id = ledger.SelectedWorkspace(run, write);
            var root = roots[id];
            var value = JsonSerializer.Serialize(invoke(root, arguments, bytes => ledger.ReserveWorkspaceWrite(run, call, id, bytes), cancellation));
            output.Validate(value);
            return Task.FromResult(value);
        }
    }
}
