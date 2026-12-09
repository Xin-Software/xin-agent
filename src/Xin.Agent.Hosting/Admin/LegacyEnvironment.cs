using System.Text;
using System.Text.RegularExpressions;
using Tomlyn;
using Tomlyn.Model;
using Xin.Agent.Core;

namespace Xin.Agent.Hosting;

// Imported keys keep their original semantics until the last pinned session using them is retired.
internal static class LegacyEnvironment
{
    internal static readonly HashSet<string> Settings = new(StringComparer.Ordinal)
    {
        "XIN_PROVIDER", "XIN_MODEL", "XIN_REVIEW_MODEL", "XIN_MODEL_PROFILES", "XIN_QUALIFIED_MODELS", "XIN_OLLAMA_PORT",
        "XIN_PROFILES", "XIN_LIMITS", "XIN_INVOCATION_LIMITS", "XIN_EXAMPLE_WORKFLOWS", "XIN_WORKFLOWS", "XIN_SKILLS",
        "XIN_PORT", "XIN_EXECUTION_SLOTS", "XIN_DEFAULT_WORKFLOW", "XIN_CALLABLES", "XIN_COMMANDS", "XIN_EXTERNAL_CONTRACT",
        "XIN_DATABASE_MIB", "XIN_NETWORK", "XIN_NETWORK_TARGETS", "XIN_WORKSPACE_TOOLS", "XIN_WORKFLOW_CACHE_ENTRIES",
        "XIN_EVENT_SOURCE", "OTEL_EXPORTER_OTLP_ENDPOINT"
    };

    internal static void Import(string file, InstallPaths paths, ICredentialStore store)
    {
        // Environment files may contain secrets. Read literal assignments without executing shell code.
        if (!PrivateFiles.Check(file)) throw new InvalidDataException("Missing environment file.");
        var root = new TomlTable { ["schema_version"] = 1L };
        var legacy = new TomlTable();
        var references = new TomlTable();
        var secrets = new Dictionary<string, string>();
        var seen = new HashSet<string>();
        foreach (var line in Encoding.UTF8.GetString(Skills.ReadFile(file, 65536)).Split('\n'))
        {
            var assignment = line.Trim();
            if (assignment.Length == 0 || assignment.StartsWith('#')) continue;
            var split = assignment.IndexOf('=');
            if (split <= 0) throw new InvalidDataException("Expected literal KEY=value assignments.");
            var key = assignment[..split];
            var value = assignment[(split + 1)..];
            if (!Regex.IsMatch(key, "^[A-Z][A-Z0-9_]{0,63}$") || !seen.Add(key) || value.Contains('$') || value.Contains('`') || value.Contains('\\'))
                throw new InvalidDataException("Unsupported environment assignment. Expand it manually before importing.");
            if (value.Length >= 2 && value[0] is '\'' or '"' && value[^1] == value[0]) value = value[1..^1];
            if (key == "XIN_STATE")
            {
                if (Path.GetFullPath(value) != paths.Data) throw new InvalidDataException("Set XIN_STATE to the existing database directory before importing.");
            }
            else if (Settings.Contains(key)) legacy[key] = value;
            else if (key is "XIN_OPERATOR_TOKEN" or "XIN_RUNNER_TOKEN")
                secrets["server." + (key == "XIN_RUNNER_TOKEN" ? "runner" : "operator")] = value;
            else if (IsSecretVariable(key))
            {
                references[key] = key;
                secrets["legacy." + key] = value;
            }
            else throw new InvalidDataException($"Unsupported setting {key}. Migrate it explicitly.");
        }
        if (!secrets.TryGetValue("server.runner", out var runner) || !secrets.TryGetValue("server.operator", out var op) ||
            runner == op || runner.Length is < 32 or > 256 || op.Length is < 32 or > 256)
            throw new InvalidDataException("Include the existing distinct runner and operator tokens in the protected import file.");
        if (legacy.Count > 0) root["legacy"] = legacy;
        if (references.Count > 0) root["legacy_credentials"] = references;
        var content = Toml.FromModel(root);
        using var held = PrivateFiles.Lock(Path.Combine(paths.ConfigDir, ".config.lock"));
        if (PrivateFiles.Check(paths.Config) && File.ReadAllText(paths.Config) != content)
            throw new InvalidDataException("Import into a fresh configuration directory before setup.");
        store.Change(map =>
        {
            foreach (var (key, value) in secrets)
            {
                if (map.TryGetValue(key, out var existing) && existing != value) throw new InvalidDataException("Existing credentials conflict with import.");
                map[key] = value;
            }
        });
        PrivateFiles.Write(paths.Config, Encoding.UTF8.GetBytes(content));
        PrivateFiles.Write(Path.Combine(paths.ConfigDir, "runner.token"), Encoding.UTF8.GetBytes(runner));
    }

    internal static bool IsSecretVariable(string name) =>
        Regex.IsMatch(name, "^[A-Z][A-Z0-9_]{0,63}$") &&
        (name.EndsWith("_TOKEN") || name.EndsWith("_KEY") || name.EndsWith("_SECRET")) &&
        name is not ("XIN_OPERATOR_TOKEN" or "XIN_RUNNER_TOKEN");
}
