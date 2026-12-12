using System.Text;
using Tomlyn;
using Tomlyn.Model;
using Xin.Agent.Core;
using Xin.Agent.Workflows;

namespace Xin.Agent.Hosting;

internal sealed class InstallPaths
{
    internal static string Xdg(string key, string fallback) => Path.Combine(Environment.GetEnvironmentVariable(key) ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), fallback), "xin-agent");
    internal string ConfigDir { get; } = Xdg("XDG_CONFIG_HOME", ".config");
    internal string Data { get; } = Path.GetFullPath(Environment.GetEnvironmentVariable("XIN_STATE") ?? Xdg("XDG_DATA_HOME", ".local/share"));
    internal string Config => Path.Combine(ConfigDir, "config.toml");
    internal FileCredentials Store => new(ConfigDir);
    internal void Prepare()
    {
        foreach (var path in new[] { ConfigDir, Data, Path.Combine(Data, "skills"), Path.Combine(Data, "workflows"), Path.Combine(Data, "workspaces") })
            PrivateFiles.DirectoryAt(path);
        if (ConfigDir.StartsWith("/usr/", StringComparison.Ordinal) || ConfigDir == Data || ConfigDir.StartsWith(Data + "/", StringComparison.Ordinal) || Data.StartsWith(ConfigDir + "/", StringComparison.Ordinal))
            throw new InvalidDataException("Configuration and execution storage must use separate directories.");
    }
}

internal static class ServerConfiguration
{
    internal const string Initial = "schema_version = 1\n";
    private static readonly Dictionary<string, ModuleSetting> Fields = new()
    {
        ["server.host"] = new("XIN_HOST", "string", "Loopback listener", ["127.0.0.1"]),
        ["updates.channel"] = new("Updates:Channel", "string", "Release channel", ["stable"]),
        ["events.source"] = new("XIN_EVENT_SOURCE", "string", "Event source identity"),
        ["events.signing_credential"] = new("XIN_EVENT_SECRET", "credential", "Current signing credential"),
        ["events.previous_signing_credential"] = new("XIN_PREVIOUS_EVENT_SECRET", "credential", "Previous signing credential"),
        ["events.token_credential"] = new("XIN_EVENT_TOKEN", "credential", "Event submission credential"),
        ["server.port"] = new("XIN_PORT", "integer", "Loopback listener"),
        ["execution.slots"] = new("XIN_EXECUTION_SLOTS", "integer", "Concurrent root executions"),
        ["storage.database_limit_mib"] = new("XIN_DATABASE_MIB", "integer", "Application database ceiling"),
        ["workflows.cache_entries"] = new("XIN_WORKFLOW_CACHE_ENTRIES", "integer", "Resident workflow bodies"),
        ["workflows.default"] = new("XIN_DEFAULT_WORKFLOW", "string", "Default workflow"),
        ["workflows.callables"] = new("XIN_CALLABLES", "string", "Callable contracts"),
        ["evidence.capture"] = new("XIN_CAPTURE_EVIDENCE", "boolean", "Capture optional execution payload evidence", DefaultValue: "true"),
        ["logging.engine_history"] = new("XIN_ENGINE_DIAGNOSTICS", "boolean", "Persist optional Elsa diagnostic history", DefaultValue: "false"),
        ["logging.level"] = new("XIN_LOG_LEVEL", "string", "Minimum log level", ["warning", "error", "information"]),
        ["telemetry.endpoint"] = new("OTEL_EXPORTER_OTLP_ENDPOINT", "string", "OTLP receiver"),
        ["limits.max_calls"] = new("Limits:Calls", "integer", "Provider call ceiling"),
        ["limits.max_input_tokens"] = new("Limits:CumulativeInput", "integer", "Input token budget"),
        ["limits.max_output_tokens"] = new("Limits:CumulativeOutput", "integer", "Output token budget"),
        ["limits.max_activities"] = new("Limits:Activities", "integer", "Activity budget"),
        ["limits.max_tool_calls"] = new("Limits:Tools", "integer", "Tool budget"),
        ["limits.max_workflow_age_seconds"] = new("Limits:RunAgeSeconds", "integer", "Execution age ceiling"),
        ["limits.reuse_settled_reservations"] = new("Limits:ReuseSettledReservations", "boolean", "Release unused token reservations after confirmed usage settlement"),
        ["limits.provider_timeout_seconds"] = new("Limits:ProviderSeconds", "integer", "Provider deadline"),
        ["invocation.max_depth"] = new("Invocation:Depth", "integer", "Child depth"),
        ["invocation.max_children"] = new("Invocation:Total", "integer", "Child count"),
        ["invocation.max_outstanding"] = new("Invocation:Outstanding", "integer", "Outstanding children"),
        ["invocation.max_batch"] = new("Invocation:Batch", "integer", "Parallel call limit"),
    };

    internal static Dictionary<string, ModuleSetting> Schema(IReadOnlyList<IXinModule> modules)
    {
        var schema = new Dictionary<string, ModuleSetting>(Fields);
        foreach (var module in modules.OfType<IConfigurableModule>())
        {
            schema.Add($"modules.{module.Section}.enabled", new($"Modules:{module.Section}:Enabled", "boolean", "Enable installed module"));
            foreach (var (name, field) in module.Settings)
            {
                schema.Add($"modules.{module.Section}.{name}", field);
            }
        }
        return schema;
    }

    internal static Dictionary<string, string?> Load(InstallPaths paths, IReadOnlyList<IXinModule> modules, ICredentialStore credentials, string? file = null)
    {
        file ??= paths.Config;
        if (!PrivateFiles.Check(file)) throw new InvalidDataException("Missing config.toml. Run xin-agent setup.");
        var text = Encoding.UTF8.GetString(Skills.ReadFile(file, 65536));
        var parsed = Toml.Parse(text);
        if (parsed.HasErrors) throw new InvalidDataException($"Invalid TOML at {parsed.Diagnostics.First().Span.Start}.");
        var root = parsed.ToModel();
        if (!root.TryGetValue("schema_version", out var version) || version is not 1L) throw new InvalidDataException("Unsupported or missing schema_version.");
        var settings = new Dictionary<string, string?>
        {
            ["Installed"] = "true",
            ["XIN_STATE"] = paths.Data,
            ["XIN_SKILLS"] = Path.Combine(paths.Data, "skills"),
            ["XIN_RUNNER_TOKEN"] = credentials.Find("server.runner"),
            ["XIN_OPERATOR_TOKEN"] = credentials.Find("server.operator")
        };
        var schema = Schema(modules);
        foreach (var rule in schema.Values)
            if (rule.DefaultValue != null) settings[rule.Key] = rule.DefaultValue;
        void Bind(TomlTable table, string prefix)
        {
            foreach (var (name, value) in table)
            {
                var field = prefix + name;
                if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-zA-Z0-9_-]+$")) throw new InvalidDataException("Invalid TOML field name.");
                if (field == "schema_version") continue;
                if (field is "access.runner_grants" or "access.operator_grants" && value is TomlArray grants)
                {
                    if (grants.Count > 256 || grants.Any(g => g is not string key || key.Length > 192 || !key.Contains('/') || key.Contains(',')))
                        throw new InvalidDataException($"Invalid {field} resource list.");
                    settings[field] = string.Join(",", grants);
                }
                else if (field == "access" && value is TomlTable access) Bind(access, "access.");
                else if (field is "legacy" or "legacy_credentials" && value is TomlTable historic)
                {
                    foreach (var (key, val) in historic)
                    {
                        if (field == "legacy" && LegacyEnvironment.Settings.Contains(key) && val is string literal) settings[key] = literal;
                        else if (field == "legacy_credentials" && LegacyEnvironment.IsSecretVariable(key) && val is string alias && alias == key)
                            settings[key] = credentials.Find("legacy." + key) ?? throw new InvalidDataException($"Missing imported credential {key}.");
                        else throw new InvalidDataException($"Invalid {field}.{key}.");
                    }
                }
                else if (field == "providers" && value is TomlTable connections)
                {
                    if (!modules.Any(m => m is IProviderConfiguration)) throw new InvalidDataException("Providers require the AI profile.");
                    if (connections.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != connections.Count) throw new InvalidDataException("Provider names must also be unique ignoring case.");
                    if (connections.Count > 32) throw new InvalidDataException("At most 32 provider connections are supported.");
                    foreach (var (id, entry) in connections)
                    {
                        if (!WorkflowDesign.Identifier(id) || entry is not TomlTable t || !t.ContainsKey("type")) throw new InvalidDataException("Invalid provider connection.");
                        var values = new Dictionary<string, string>();
                        foreach (var (key, setting) in t)
                            if (setting is string s && key is "type" or "credential" or "base_url") values.Add(key, s);
                            else throw new InvalidDataException($"Invalid providers.{id}.{key}.");
                        var credential = values.GetValueOrDefault("credential");
                        if (credential != null && !WorkflowDesign.Identifier(credential)) throw new InvalidDataException($"Invalid providers.{id}.credential.");
                        foreach (var pair in values) settings[$"Connections:{id}:{pair.Key}"] = pair.Value;
                        if (credential != null) settings[$"Connections:{id}:secret"] = credentials.Find("provider." + credential);
                    }
                }
                else if (value is TomlTable nested && schema.Keys.Any(k => k.StartsWith(field + "."))) Bind(nested, field + ".");
                else if (schema.TryGetValue(field, out var rule) && (rule.Type switch { "integer" => value is long, "boolean" => value is bool, _ => value is string })
                    && (rule.Choices == null || rule.Choices.Contains(value.ToString())))
                    settings[rule.Key] = rule.Type == "credential"
                        ? WorkflowDesign.Identifier((string)value) ? credentials.Find("resource." + value) ?? throw new InvalidDataException($"Missing credential for {field}.") : throw new InvalidDataException($"Invalid credential reference at {field}.")
                        : value.ToString();
                else throw new InvalidDataException(schema.TryGetValue(field, out var expected)
                    ? $"Invalid {field}. Expected {expected.Type}{(expected.Choices == null ? "" : " (" + string.Join(", ", expected.Choices) + ")")}."
                    : $"Unknown field {field}. See xin-agent config reference.");
            }
        }
        Bind(root, "");
        return settings;
    }
}
