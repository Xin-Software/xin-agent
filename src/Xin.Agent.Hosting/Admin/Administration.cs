using Microsoft.Data.Sqlite;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xin.Agent.Core;
using Xin.Agent.Workflows;

namespace Xin.Agent.Hosting;

internal static class Administration
{
    internal static async Task<int> Execute(string[] args, IReadOnlyList<IXinModule> modules)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var paths = new InstallPaths();
        var store = paths.Store;
        try
        {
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
                Console.WriteLine($"Configuration ready in {paths.ConfigDir}. Run xin-agent start. Open the terminal client and choose Connect. F6 opens the workflow editor.");
                if (args.Length == 1 && !Console.IsInputRedirected && modules.Any(m => m is IProviderConfiguration))
                {
                    Console.Write("Configure an OpenAI API key now? [y/N] ");
                    if (Console.ReadLine()?.Equals("y", StringComparison.OrdinalIgnoreCase) == true)
                        return await Execute(["auth", "login", "openai"], modules);
                }
                return 0;
            }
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
            if (args is ["config", "edit"])
            {
                using var held = PrivateFiles.Lock(Path.Combine(paths.ConfigDir, ".config.lock"));
                if (!PrivateFiles.Check(paths.Config)) throw new InvalidDataException("Run xin-agent setup first.");
                var candidate = Path.Combine(paths.ConfigDir, $".edit-{Guid.NewGuid():N}.toml");
                try
                {
                    PrivateFiles.Write(candidate, Skills.ReadFile(paths.Config, 65536));
                    var info = new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("EDITOR") ?? "vi") { UseShellExecute = false };
                    info.ArgumentList.Add(candidate);
                    using var editor = System.Diagnostics.Process.Start(info)!;
                    await editor.WaitForExitAsync();
                    if (editor.ExitCode != 0) return editor.ExitCode;
                    var proposed = ServerConfiguration.Load(paths, modules, store, candidate);
                    Validate(new ConfigurationBuilder().AddInMemoryCollection(proposed).Build(), modules);
                    PrivateFiles.Write(paths.Config, Skills.ReadFile(candidate, 65536));
                    Console.WriteLine("Configuration saved. Restart the service to apply.");
                }
                finally { File.Delete(candidate); }
                return 0;
            }
            var values = ServerConfiguration.Load(paths, modules, store);
            // Preserve explicit deployment overrides, including historical aliases when an operator opts in.
            foreach (var key in values.Keys.Concat(LegacyEnvironment.Settings).Concat(["XIN_LOG_LEVEL", "XIN_EVENT_SECRET", "XIN_EVENT_TOKEN", "XIN_PREVIOUS_EVENT_SECRET", "OPENAI_API_KEY"]).Distinct().ToArray())
                if ((key.StartsWith("XIN_") || LegacyEnvironment.Settings.Contains(key) || LegacyEnvironment.IsSecretVariable(key)) && Environment.GetEnvironmentVariable(key) is { } value) values[key] = value;
            if (args is ["run", "--port", var port]) values["XIN_PORT"] = port;
            var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var address = Validate(config, modules);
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
                        else Console.WriteLine(redaction.Redact(prefix + key + " = " + JsonSerializer.Serialize(value)));
                    }
                }
                Show(document, "");
                return 0;
            }
            if (args is ["address"]) { Console.WriteLine(address); return 0; }
            var connections = config.GetSection("Connections").GetChildren().ToArray();
            if (args is ["auth", "list"] or ["auth", "status"])
            {
                foreach (var c in connections)
                    Console.WriteLine($"{c.Key}\t{c["type"]}\t{(c["credential"] == null ? "no credential required" : c["secret"] == null ? "authentication required" : "credential stored")}");
                return 0;
            }
            if (args is ["auth", "login" or "logout", var id, ..] && (args.Length == 3 || args is [_, "login", _, "--stdin"]))
            {
                var c = connections.SingleOrDefault(c => c.Key == id);
                bool bootstrap = c == null && id == "openai" && args[1] == "login" && modules.Any(m => m is IProviderConfiguration);
                if (c == null && !bootstrap) throw new InvalidDataException("Unknown connection. Define it in config.toml first.");
                var reference = bootstrap ? "openai" : c!["credential"] ?? throw new InvalidDataException("This provider uses no credential.");
                var key = "provider." + reference;
                if (args[1] == "logout") store.Change(map => map.Remove(key));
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
            if (args is ["models", "list" or "refresh"] or ["models", "list" or "refresh", "--provider", _])
            {
                var names = args.Length == 4 ? [args[3]] : connections.Select(c => c.Key).ToArray();
                foreach (var name in names)
                    Console.WriteLine(await http.GetStringAsync($"/v1/models/{Uri.EscapeDataString(name)}?refresh={args[1] == "refresh"}"));
                return 0;
            }
            if (args is ["doctor"])
            {
                Console.WriteLine($"Configuration and permissions valid. Data directory {paths.Data}");
                foreach (var name in new[] { "xin.db", "elsa.db" })
                {
                    var file = Path.Combine(paths.Data, name);
                    if (!File.Exists(file)) { Console.WriteLine($"{name} will be created on first start."); continue; }
                    using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly }.ToString());
                    db.Open();
                    using var command = db.CreateCommand();
                    command.CommandText = "PRAGMA quick_check";
                    if (!Equals(command.ExecuteScalar(), "ok")) throw new InvalidDataException($"{name} failed SQLite quick_check");
                    Console.WriteLine($"{name} readable and consistent");
                }
                Console.WriteLine(File.ReadLines("/proc/meminfo").First(line => line.StartsWith("MemAvailable:")));
                Console.WriteLine(File.Exists("/usr/bin/bwrap") ? "Bubblewrap installed" : "Bubblewrap unavailable");
                foreach (var c in connections)
                    Console.WriteLine(await http.GetStringAsync($"/v1/models/{Uri.EscapeDataString(c.Key)}"));
                return 0;
            }
            throw new InvalidDataException("Unknown command or options. Run xin-agent --help.");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Console.Error.WriteLine(e is InvalidDataException or IOException or UnauthorizedAccessException ? e.Message : $"Command failed ({e.GetType().Name}). Check configuration, service status and logs.");
            return 1;
        }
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
