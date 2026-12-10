using System.Text.Json;
using Xin.Agent.Core;

namespace Xin.Agent.Tools;

public static class ToolRegistry
{
    public const int MaximumTools = 32;
    public static string DirectoryPath(string state) => Path.Combine(state, "registered-tools");
    public static IEnumerable<ToolPackage> Load(string state, ProtectedValues secrets, SandboxLimits? limits = null)
    {
        var directory = DirectoryPath(state);
        if (!Directory.Exists(directory)) yield break;
        Skills.CheckPath(directory);
        var slot = new SemaphoreSlim(1, 1);
        var entries = Directory.EnumerateFiles(directory, "*.active").Take(MaximumTools + 1).ToArray();
        if (entries.Length > MaximumTools) throw new InvalidDataException("Too many active tools.");
        foreach (var path in entries)
        {
            var revision = System.Text.Encoding.ASCII.GetString(Skills.ReadFile(path, 64));
            if (revision.Length != 64 || !revision.All(char.IsAsciiHexDigitLower))
                throw new InvalidDataException("Invalid active tool revision.");
            var bytes = Skills.ReadFile(Path.Combine(directory, revision + ".json"), 256 * 1024);
            var snapshot = JsonSerializer.Deserialize<ToolSnapshot>(bytes) ?? throw new InvalidDataException("Missing tool snapshot.");
            var tool = new ToolPackage(snapshot, secrets, slot, state, limits);
            if (tool.Resource.Revision != revision || tool.Resource.Id != Path.GetFileNameWithoutExtension(path))
                throw new InvalidDataException("Registered tool integrity check failed.");
            yield return tool;
        }
    }
}
