using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;

namespace Xin.Agent.Service;

public sealed record Resource(string Type, string Id, int SchemaVersion, string Revision, string Description);

public sealed partial class Skills
{
    private readonly Dictionary<string, (Resource Resource, string Content)> entries = new(StringComparer.Ordinal);

    // Snapshot only explicitly configured, operator-owned files. A running process never follows a client-provided path.
    public Skills(string? directory)
    {
        if (directory == null) return;
        var root = Path.GetFullPath(directory);
        CheckPath(root);
        foreach (var path in Directory.EnumerateDirectories(root).Take(65))
        {
            if (entries.Count == 64) throw new InvalidDataException("Skill count exceeds 64");
            var file = Path.Combine(path, "SKILL.md");
            var bytes = ReadFile(file, 16384);
            var text = new UTF8Encoding(false, true).GetString(bytes).Replace("\r\n", "\n");
            var header = Header().Match(text);
            if (!header.Success || header.Groups[1].Value != Path.GetFileName(path))
                throw new InvalidDataException("Unsupported skill front matter or mismatched name");
            var id = header.Groups[1].Value;
            var resource = new Resource("skill", id, 1, Convert.ToHexStringLower(SHA256.HashData(bytes)), header.Groups[2].Value);
            entries.Add(id, (resource, text[header.Length..]));
        }
    }

    public IEnumerable<Resource> Metadata => entries.Values.Select(entry => entry.Resource).OrderBy(r => r.Id);
    public (Resource Resource, string Content) Read(string id) =>
        entries.TryGetValue(id, out var entry) ? entry : throw new ApiError(404, "unknown_skill");

    internal static void CheckPath(string path)
    {
        for (string? current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Symlinked configuration paths are unsupported");
    }

    public static byte[] ReadFile(string path, int maximum)
    {
        CheckPath(path);
        using var file = File.OpenRead(path);
        if (!file.CanSeek || file.Length > maximum) throw new InvalidDataException("Configuration file exceeds size limit");
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw new InvalidDataException("Configuration changed while reading");
        return bytes;
    }

    [GeneratedRegex(@"\A---\nname: ([a-z0-9][a-z0-9-]{0,63})\ndescription: ([^\r\n]{1,256})\n---\n", RegexOptions.CultureInvariant)]
    private static partial Regex Header();
}

[Activity("Xin")]
public sealed class ReadSkill : CodeActivity
{
    protected override void Execute(ActivityExecutionContext context)
    {
        var id = context.GetWorkflowInput<string>("prompt") ?? "";
        var (resource, content) = context.GetRequiredService<Skills>().Read(id);
        context.GetRequiredService<RunStore>().RecordResource(context.RootRun(), resource);
        context.WorkflowExecutionContext.Output["result"] = content;
    }
}

public sealed partial class RunStore
{
    public void RecordSelectionFallback(string run) => Write(() =>
    {
        Append(run, "resource.selection_fallback");
        return 0;
    });

    public void RecordResource(string run, Resource resource) => Write(() =>
    {
        Exec("INSERT INTO resolutions(run,type,id,revision) VALUES($0,$1,$2,$3)", run, resource.Type, resource.Id, resource.Revision);
        Append(run, "resource.resolved", new { resource.Type, resource.Id, resource.Revision });
        return 0;
    });

    public List<object> Resolved(string owner, string run)
    {
        lock (sync)
        {
            Get(owner, run);
            return Rows<object>("SELECT type,id,revision FROM resolutions WHERE run=$0 ORDER BY rowid LIMIT 128",
                r => new { type = r.GetString(0), id = r.GetString(1), revision = r.GetString(2) }, run);
        }
    }
}
