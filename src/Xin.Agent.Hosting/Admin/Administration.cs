using Microsoft.Data.Sqlite;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xin.Agent.Core;
using Xin.Agent.Workflows;

namespace Xin.Agent.Hosting;

internal static partial class Administration
{
    internal static async Task<int> Execute(string[] args, IReadOnlyList<IXinModule> modules)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var paths = new InstallPaths();
        var store = paths.Store;
        try
        {
            if (args.FirstOrDefault() == "types") return TypeAdministration.Command(paths.Data, args);
            if (args is ["workspace", "create", var workspace]) return CreateWorkspace(paths, workspace);
            if (args.FirstOrDefault() == "tools" && args.ElementAtOrDefault(1) != "test") return ManageTools(paths, args);
            if (args is ["config", "migrate-env", var environmentFile])
            {
                paths.Prepare();
                LegacyEnvironment.Import(Path.GetFullPath(environmentFile), paths, store);
                Console.WriteLine("Environment imported. Review config.toml and run config validate before starting the service.");
                return 0;
            }
            if (args is ["setup"] or ["setup", "--non-interactive"])
            {
                paths.Prepare();
                using var held = PrivateFiles.Lock(Path.Combine(paths.ConfigDir, ".setup.lock"));
                if (!PrivateFiles.Check(paths.Config))
                {
                    var sample = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../examples/workflows/approve-request.json"));
                    var workflows = Path.Combine(paths.Data, "workflows");
                    if (File.Exists(sample) && !File.Exists(Path.Combine(paths.Data, "xin.db")) && !Directory.EnumerateFileSystemEntries(workflows).Any())
                        PrivateFiles.Write(Path.Combine(workflows, "approve-request.json"), Skills.ReadFile(sample, 16384));
                    PrivateFiles.Write(paths.Config, Encoding.UTF8.GetBytes(ServerConfiguration.Initial));
                }
                store.Change(map =>
                {
                    foreach (var key in new[] { "server.runner", "server.operator" })
                        if (!map.ContainsKey(key)) map.Add(key, FileCredentials.NewToken());
                });
                var client = Path.Combine(paths.ConfigDir, "runner.token");
                var runner = store.Find("server.runner")!;
                if (!PrivateFiles.Check(client) || File.ReadAllText(client) != runner)
                    PrivateFiles.Write(client, Encoding.UTF8.GetBytes(runner));
                Console.WriteLine($"Configuration ready in {paths.ConfigDir}. Run xin-agent start (or xin-agent run in the foreground). On your workstation, run xin for sessions or xin-web for authoring.");
                if (args.Length == 1 && !Console.IsInputRedirected && modules.Any(m => m is IProviderConfiguration))
                {
                    var cfg = new ConfigurationBuilder().AddInMemoryCollection(ServerConfiguration.Load(paths, modules, store)).Build();
                    var types = modules.OfType<IProviderConfiguration>().SelectMany(m => m.DescribeProviders(cfg)).ToArray();
                    var type = Prompt($"Provider ({string.Join(", ", types.Select(t => t.Type))}, skip)", "skip");
                    if (type != "skip")
                    {
                        var adapter = types.SingleOrDefault(t => t.Type == type) ?? throw new InvalidDataException("Unknown provider type.");
                        var connectionName = Prompt("Connection name", type);
                        var endpoint = Prompt("Service endpoint", adapter.Endpoint.ToString());
                        if (await Execute(["provider", "add", connectionName, type, endpoint], modules) != 0) return 1;
                        if (adapter.UsesApiKey && Prompt("Store an API key now? y/N", "n").Equals("y", StringComparison.OrdinalIgnoreCase))
                            if (await Execute(["auth", "login", connectionName], modules) != 0) return 1;
                        if (Prompt("Test connection using model discovery? y/N", "n").Equals("y", StringComparison.OrdinalIgnoreCase))
                            return await Execute(["provider", "test", connectionName], modules);
                    }
                }
                return 0;
            }
            if (args is ["config", "path"]) { Console.WriteLine(paths.Config); return 0; }
            if (args is ["config", "reference"])
            {
                foreach (var (name, rule) in ServerConfiguration.Schema(modules))
                {
                    Console.WriteLine($"# {rule.Description} · {rule.Type}{(rule.Choices == null ? "" : " (" + string.Join(", ", rule.Choices) + ")")}");
                    var setting = Default(name, rule);
                    Console.WriteLine($"# {name} = {(setting == null ? "(optional)" : rule.Type == "string" ? JsonSerializer.Serialize(setting) : setting)}");
                }
                Console.WriteLine("# providers.NAME: configure a named connection with xin-agent provider add.\n# access.runner_grants and access.operator_grants: arrays of resource keys.");
                return 0;
            }
            if (args is ["upgrade-preflight"])
            {
                if (File.Exists(Path.Combine(paths.Data, "xin.db")) != File.Exists(Path.Combine(paths.Data, "elsa.db"))) throw new InvalidDataException("Incomplete database pair. Restore both databases from a consistent backup.");
                foreach (var name in new[] { "xin.db", "elsa.db" })
                    if (File.Exists(Path.Combine(paths.Data, name))) CheckDatabase(Path.Combine(paths.Data, name));
                return 0;
            }
            if (args is ["status"] or ["status", "--json"]) return await Status(paths, modules, args.Length > 1);
            if (args is ["doctor"]) return await Diagnose(paths, modules);
            paths.Prepare();
            if (args is ["auth", "set", _] or ["auth", "set", _, "--stdin"])
            {
                var name = args[2];
                if (!WorkflowDesign.Identifier(name)) throw new InvalidDataException("Invalid credential reference.");
                var value = args.Length == 4 ? Console.ReadLine() : ReadSecret();
                if (string.IsNullOrWhiteSpace(value) || value.Length > 4096 || value.Any(char.IsControl)) throw new InvalidDataException("Invalid credential.");
                store.Change(map => map["resource." + name] = value);
                Console.WriteLine("Credential stored. Restart the service to apply.");
                return 0;
            }
            if (args is ["config", "edit"] or ["config", "edit", "--resume", _])
            {
                using var held = PrivateFiles.Lock(Path.Combine(paths.ConfigDir, ".config.lock"));
                if (!PrivateFiles.Check(paths.Config)) throw new InvalidDataException("Run xin-agent setup first.");
                var candidate = Path.Combine(paths.ConfigDir, $".edit-{Guid.NewGuid():N}.toml");
                if (args.Length == 4)
                {
                    if (!System.Text.RegularExpressions.Regex.IsMatch(args[3], @"^\.edit-[0-9a-f]{32}\.toml$")) throw new InvalidDataException("Invalid draft name.");
                    candidate = Path.Combine(paths.ConfigDir, args[3]);
                    if (!PrivateFiles.Check(candidate)) throw new InvalidDataException("Draft missing.");
                }
                else PrivateFiles.Write(candidate, Skills.ReadFile(paths.Config, 65536));
                Console.WriteLine($"Draft: {candidate}. To resume: xin-agent config edit --resume {Path.GetFileName(candidate)}");
                var info = new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("EDITOR") ?? "vi") { UseShellExecute = false };
                info.ArgumentList.Add(candidate);
                using var editor = System.Diagnostics.Process.Start(info)!;
                await editor.WaitForExitAsync();
                if (editor.ExitCode != 0) return editor.ExitCode;
                var proposed = ServerConfiguration.Load(paths, modules, store, candidate);
                Validate(new ConfigurationBuilder().AddInMemoryCollection(proposed).Build(), modules);
                PrivateFiles.Write(paths.Config, Skills.ReadFile(candidate, 65536));
                Console.WriteLine("Configuration saved. Restart the service to apply.");

                File.Delete(candidate);
                return 0;
            }
            if (args is ["config", "set", var field, var raw])
            {
                if (!ServerConfiguration.Schema(modules).TryGetValue(field, out var rule))
                    throw new InvalidDataException("Unknown setting. See xin-agent config reference.");
                var parts = field.Split('.');
                EditTable(paths, modules, root =>
                {
                    var section = root;
                    foreach (var part in parts[..^1]) section = Section(section, part);
                    section[parts[^1]] = rule.Type switch
                    {
                        "integer" when long.TryParse(raw, out var n) => n,
                        "boolean" when bool.TryParse(raw, out var flag) => flag,
                        "integer" or "boolean" => throw new InvalidDataException($"{field} expects {rule.Type}."),
                        _ => raw
                    };
                });
                return 0;
            }
            var values = ServerConfiguration.Load(paths, modules, store);
            var overridden = ApplyEnvironment(values);
            if (args is ["run", "--port", var port]) values["XIN_PORT"] = port;
            var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var address = Validate(config, modules);
            if (args is ["tools", "test", _, "--stdin"] or ["tools", "test", _, "--stdin", "--workspace", _])
                return await TestTool(address, config["XIN_OPERATOR_TOKEN"]!, args[2], args.Length == 6 ? args[5] : null);
            if (args is ["run"] or ["run", "--port", _])
            {
                Directory.SetCurrentDirectory(paths.Data);
                IReadOnlySet<string>? Grants(string key) => config[key]?.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
                var principals = new LocalPrincipals(LocalPrincipals.Dedicated.Runner with { ResourceGrants = Grants("access.runner_grants") },
                    LocalPrincipals.Dedicated.Operator with { ResourceGrants = Grants("access.operator_grants") });
                var catalog = new Catalog();
                store.Protect(catalog.Secrets);
                await HostApplication.RunAsync([], capabilities: catalog, principals: principals, modules: modules, settings: values);
                return 0;
            }
            if (args is ["config", "validate"]) { Console.WriteLine("Configuration valid. Restart the service after changes."); return 0; }
            if (args is ["config", "show"])
            {
                // Regenerate TOML from validated fields. Comments may contain unrelated sensitive text.
                var document = Tomlyn.Toml.ToModel(Encoding.UTF8.GetString(Skills.ReadFile(paths.Config, 65536)));
                var redaction = new ProtectedValues();
                store.Protect(redaction);
                foreach (var (key, value) in values)
                    if (LegacyEnvironment.IsSecretVariable(key) || key.EndsWith(":secret") || key.EndsWith("_TOKEN")) redaction.Register(value);
                void Show(Tomlyn.Model.TomlTable table, string prefix)
                {
                    foreach (var (key, value) in table)
                    {
                        if (value is Tomlyn.Model.TomlTable sub) Show(sub, prefix + key + ".");
                        else
                        {
                            object safe = value switch
                            {
                                string text => redaction.Redact(text),
                                Tomlyn.Model.TomlArray array => array.Select(v => v is string item ? redaction.Redact(item) : v).ToArray(),
                                _ => value
                            };
                            Console.WriteLine(redaction.Redact(prefix + key) + " = " + JsonSerializer.Serialize(safe));
                        }
                    }
                }
                Show(document, "");
                return 0;
            }
            if (args is ["provider", ..]) return await Provider(args, config, paths, modules);
            if (args is ["config", "show", "--effective"] or ["config", "get", _])
            {
                var schema = ServerConfiguration.Schema(modules);
                foreach (var c in config.GetSection("Connections").GetChildren())
                    foreach (var key in new[] { "type", "base_url", "credential" })
                        if (c[key] != null) schema[$"providers.{c.Key}.{key}"] = new($"Connections:{c.Key}:{key}", "string", "Configured connection");
                foreach (var key in new[] { "access.runner_grants", "access.operator_grants" })
                    schema[key] = new(key, "string", "Principal resource grants", DefaultValue: "(unrestricted)");
                if (args[1] == "get" && !schema.ContainsKey(args[2])) throw new InvalidDataException("Unknown setting. See config reference.");
                var redact = new ProtectedValues();
                store.Protect(redact);
                foreach (var (key, value) in values) if (LegacyEnvironment.IsSecretVariable(key) || key.EndsWith(":secret") || key.EndsWith("_TOKEN")) redact.Register(value);
                foreach (var (name, rule) in schema.Where(k => args[1] == "show" || k.Key == args[2]))
                {
                    var def = Default(name, rule);
                    var current = config[rule.Key];
                    var display = rule.Type == "credential" && current != null ? "[protected]" : current ?? def ?? "(unset)";
                    var source = overridden.Contains(rule.Key) ? "environment" : current == null || current == def ? "default or configured default" : "configuration";
                    Console.WriteLine(redact.Redact($"{name} = {JsonSerializer.Serialize(redact.Redact(display))}  # {source}"));
                }
                return 0;
            }
            if (args is ["address"]) { Console.WriteLine(address); return 0; }
            var connections = config.GetSection("Connections").GetChildren().ToArray();
            if (args is ["auth", "list"] or ["auth", "status"])
            {
                if (connections.Length == 0) Console.WriteLine("No provider connections. Run xin-agent provider add.");
                foreach (var c in connections)
                    Console.WriteLine($"{c.Key}\t{c["type"]}\t{(c["credential"] == null ? "no credential required" : c["secret"] == null ? "authentication required" : "credential stored")}");
                return 0;
            }
            if (args is ["auth", "login" or "logout", var id, ..] && (args.Length == 3 || args is [_, "login", _, "--stdin"] or [_, "logout", _, "--yes"]))
            {
                var c = connections.SingleOrDefault(c => c.Key == id);
                bool bootstrap = c == null && id == "openai" && args[1] == "login" && modules.Any(m => m is IProviderConfiguration);
                if (c == null && !bootstrap) throw new InvalidDataException("Unknown connection. Define it in config.toml first.");
                var reference = bootstrap ? "openai" : c!["credential"] ?? throw new InvalidDataException("This provider uses no credential.");
                var key = "provider." + reference;
                if (args[1] == "logout")
                {
                    using var held = PrivateFiles.Lock(Path.Combine(paths.ConfigDir, ".config.lock"));
                    var latest = new ConfigurationBuilder().AddInMemoryCollection(ServerConfiguration.Load(paths, modules, store)).Build();
                    if (latest[$"Connections:{id}:credential"] != reference) throw new InvalidDataException("Connection changed. Retry logout.");
                    var affected = latest.GetSection("Connections").GetChildren().Where(x => x["credential"] == reference).Select(x => x.Key).ToArray();
                    Console.WriteLine("Removing credential used by " + string.Join(", ", affected));
                    if (affected.Length > 1 && args.Length == 3 && (Console.IsInputRedirected || Prompt("Remove shared credential? y/N", "n") != "y"))
                        throw new InvalidDataException("Credential retained. Use --yes to confirm shared removal.");
                    store.Change(map => map.Remove(key));
                }
                else
                {
                    var secret = args.Length == 4 ? Console.ReadLine() : ReadSecret();
                    if (string.IsNullOrWhiteSpace(secret) || secret.Length > 4096 || secret.Any(char.IsControl)) throw new InvalidDataException("Invalid credential.");
                    if (bootstrap)
                    {
                        using var held = PrivateFiles.Lock(Path.Combine(paths.ConfigDir, ".config.lock"));
                        var latest = ServerConfiguration.Load(paths, modules, store);
                        if (!latest.Keys.Any(k => k.StartsWith("Connections:openai:", StringComparison.OrdinalIgnoreCase)))
                            PrivateFiles.Write(paths.Config, Encoding.UTF8.GetBytes(File.ReadAllText(paths.Config) + "\n[providers.openai]\ntype = \"openai\"\ncredential = \"openai\"\n"));
                        else if (latest["Connections:openai:credential"] != reference) throw new InvalidDataException("Connection changed. Retry login.");
                    }
                    store.Change(map => map[key] = secret);
                }
                Console.WriteLine("Credential store updated. Restart the service to apply.");
                return 0;
            }
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config["XIN_OPERATOR_TOKEN"]);
            var machine = args.LastOrDefault() == "--json";
            if (machine) args = args[..^1];
            if (args is ["models", "list" or "refresh"] or ["models", "list" or "refresh", "--provider", _])
            {
                var names = args.Length == 4 ? [args[3]] : connections.Select(c => c.Key).ToArray();
                var results = new List<JsonElement>();
                foreach (var name in names)
                {
                    var result = JsonSerializer.Deserialize<JsonElement>(await http.GetStringAsync($"/v1/models/{Uri.EscapeDataString(name)}?refresh={args[1] == "refresh"}"));
                    results.Add(result);
                    if (machine) continue;
                    Console.WriteLine($"{name}: {DiscoveryStatus(result.GetProperty("status").GetString())}");
                    foreach (var model in result.GetProperty("models").EnumerateArray())
                    {
                        var caps = model.GetProperty("capabilities");
                        Console.WriteLine($"  {model.GetProperty("id").GetString(),-28} tools: {caps.GetProperty("toolCalling")}   structured output: {caps.GetProperty("structuredOutput")}   reasoning: {caps.GetProperty("reasoning")}");
                    }
                }
                if (machine) Console.WriteLine(JsonSerializer.Serialize(results));
                else if (names.Length == 0) Console.WriteLine("No provider connections. Run xin-agent provider add.");
                return 0;
            }
            throw new InvalidDataException("Unknown command or options. Run xin-agent --help.");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Console.Error.WriteLine(e switch
            {
                InvalidDataException or IOException or UnauthorizedAccessException => e.Message,
                HttpRequestException => "The service request failed. Run xin-agent status and check your connection name and credentials.",
                OperationCanceledException => "The service took too long to respond. Run xin-agent doctor.",
                _ => "Command failed. Run xin-agent doctor and inspect xin-agent logs."
            });
            return 1;
        }
    }

    private static string? Default(string name, ModuleSetting rule)
    {
        var defaults = new Dictionary<string, string?>
        {
            ["XIN_PORT"] = "7331",
            ["XIN_HOST"] = "127.0.0.1",
            ["XIN_EXECUTION_SLOTS"] = "1",
            ["XIN_DATABASE_MIB"] = "512",
            ["XIN_WORKFLOW_CACHE_ENTRIES"] = "16",
            ["Updates:Channel"] = "stable",
            ["XIN_LOG_LEVEL"] = "warning"
        };
        var def = rule.DefaultValue ?? defaults.GetValueOrDefault(rule.Key);
        if (rule.Key.StartsWith("Limits:")) def = typeof(ExecutionLimits).GetProperty(rule.Key[7..])?.GetValue(new ExecutionLimits())?.ToString();
        if (rule.Key.StartsWith("Invocation:")) def = typeof(InvocationLimits).GetProperty(rule.Key[11..])?.GetValue(new InvocationLimits())?.ToString();
        if (name.StartsWith("modules.") && name.EndsWith(".enabled")) def = "true";
        return def;
    }

    private static HashSet<string> ApplyEnvironment(Dictionary<string, string?> values)
    {
        var overridden = new HashSet<string>();
        // Preserve explicit deployment overrides, including historical aliases when an operator opts in.
        foreach (var key in values.Keys.Concat(LegacyEnvironment.Settings).Concat(["XIN_LOG_LEVEL", "XIN_EVENT_SECRET", "XIN_EVENT_TOKEN", "XIN_PREVIOUS_EVENT_SECRET", "OPENAI_API_KEY"]).Distinct().ToArray())
            if ((key.StartsWith("XIN_") || LegacyEnvironment.Settings.Contains(key) || LegacyEnvironment.IsSecretVariable(key)) && Environment.GetEnvironmentVariable(key) is { } value) { values[key] = value; overridden.Add(key); }
        return overridden;
    }

    private static string Validate(IConfiguration config, IReadOnlyList<IXinModule> modules)
    {
        foreach (var module in modules.OfType<IConfigurableModule>().Where(m => config.GetValue($"Modules:{m.Section}:Enabled", true)))
            module.ValidateConfiguration(config);
        foreach (var provider in modules.OfType<IProviderConfiguration>()) provider.ValidateConnections(config);
        int Number(string key, int fallback, int min, int max) =>
            config[key] == null ? fallback : int.TryParse(config[key], out var n) && n >= min && n <= max ? n : throw new InvalidDataException($"Invalid {key} (expected {min}–{max}).");
        var address = $"http://127.0.0.1:{Number("XIN_PORT", 7331, 1, 65535)}";
        Number("XIN_EXECUTION_SLOTS", 1, 1, 8);
        Number("XIN_WORKFLOW_CACHE_ENTRIES", 16, 1, 256);
        Number("XIN_DATABASE_MIB", 512, 1, 16384);
        ExecutionLimits.Validate(config.GetSection("Limits").Get<ExecutionLimits>() ?? new());
        InvocationLimits.Validate(config.GetSection("Invocation").Get<InvocationLimits>() ?? new());
        var runner = config["XIN_RUNNER_TOKEN"];
        var op = config["XIN_OPERATOR_TOKEN"];
        if (runner is not { Length: >= 32 and <= 256 } || op is not { Length: >= 32 and <= 256 } || runner == op)
            throw new InvalidDataException("Missing or invalid server credentials. Run xin-agent setup.");
        return address;
    }

    private static string ReadSecret()
    {
        if (Console.IsInputRedirected) throw new InvalidDataException("Use auth login CONNECTION --stdin for non-interactive input.");
        Console.Write("API key (hidden): ");
        var result = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace && result.Length > 0) result.Length--;
            else if (!char.IsControl(key.KeyChar) && result.Length < 4097) result.Append(key.KeyChar);
        }
        Console.WriteLine();
        return result.ToString();
    }
}
