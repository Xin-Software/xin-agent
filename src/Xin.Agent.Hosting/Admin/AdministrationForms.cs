using Microsoft.Data.Sqlite;
using System.Text;
using System.Text.Json;
using Tomlyn;
using Tomlyn.Model;
using Xin.Agent.Core;
using Xin.Agent.Workflows;

namespace Xin.Agent.Hosting;

internal static partial class Administration
{
    private static string Prompt(string label, string fallback)
    {
        if (Console.IsInputRedirected) throw new InvalidDataException($"Specify {label} for unattended use.");
        Console.Write($"{label} [{fallback}]: ");
        return Console.ReadLine()?.Trim() is { Length: > 0 } result ? result : fallback;
    }

    private static void EditTable(InstallPaths paths, IReadOnlyList<IXinModule> modules, Action<TomlTable> change)
    {
        using var held = PrivateFiles.Lock(Path.Combine(paths.ConfigDir, ".config.lock"));
        if (!PrivateFiles.Check(paths.Config)) throw new InvalidDataException("Run xin-agent setup first.");
        var table = Toml.ToModel(Encoding.UTF8.GetString(Skills.ReadFile(paths.Config, 65536)));
        change(table);
        var candidate = paths.Config + "." + Guid.NewGuid().ToString("N");
        try
        {
            var bytes = Encoding.UTF8.GetBytes(Toml.FromModel(table));
            PrivateFiles.Write(candidate, bytes);
            var proposed = ServerConfiguration.Load(paths, modules, paths.Store, candidate);
            Validate(new ConfigurationBuilder().AddInMemoryCollection(proposed).Build(), modules);
            PrivateFiles.Write(paths.Config, bytes);
        }
        finally { File.Delete(candidate); }
        Console.WriteLine("Configuration saved. Run xin-agent restart to apply.");
    }

    private static TomlTable Section(TomlTable parent, string name)
    {
        if (!parent.TryGetValue(name, out var child)) parent[name] = child = new TomlTable();
        return child as TomlTable ?? throw new InvalidDataException($"Expected a table at {name}.");
    }

    private static async Task<int> Provider(string[] args, IConfiguration config, InstallPaths paths, IReadOnlyList<IXinModule> modules)
    {
        var adapters = modules.OfType<IProviderConfiguration>().SelectMany(module =>
            module.DescribeProviders(config).Select(type => (type, module))).ToDictionary(p => p.type.Type);
        var connections = config.GetSection("Connections").GetChildren().ToArray();
        var json = args.LastOrDefault() == "--json";
        if (json) args = args[..^1];
        if (args is ["provider", "list"] or ["provider", "show", _])
        {
            var protectedValues = new ProtectedValues();
            paths.Store.Protect(protectedValues);
            var rows = connections.Where(c => args.Length == 2 || c.Key == args[2]).Select(c => new
            {
                name = protectedValues.Redact(c.Key),
                type = c["type"],
                endpoint = protectedValues.Redact(c["base_url"] ?? adapters.GetValueOrDefault(c["type"]!).type?.Endpoint.ToString() ?? "provider default"),
                credential = c["credential"] == null ? "not required" : c["secret"] == null ? "missing" : "stored (unverified)"
            }).ToArray();
            if (args.Length == 3 && rows.Length == 0) throw new InvalidDataException("Unknown provider connection.");
            if (json) Console.WriteLine(protectedValues.Redact(JsonSerializer.Serialize(rows)));
            else if (rows.Length == 0) Console.WriteLine("No provider connections. Run xin-agent provider add, or use a deterministic workflow.");
            else foreach (var row in rows) Console.WriteLine(protectedValues.Redact($"{row.name,-20} {row.type,-12} {row.endpoint}   Credential: {row.credential}"));
            return 0;
        }
        if (args is ["provider", "test", var name])
        {
            var c = connections.SingleOrDefault(c => c.Key == name) ?? throw new InvalidDataException("Unknown provider connection.");
            var protectedValues = new ProtectedValues();
            paths.Store.Protect(protectedValues);
            if (!adapters.TryGetValue(c["type"]!, out var registered)) throw new InvalidDataException("This provider has no connection test.");
            var result = JsonSerializer.SerializeToElement(await registered.module.TestConnection(config, name, protectedValues));
            var status = result.GetProperty("status").GetString();
            if (json) Console.WriteLine(result);
            else Console.WriteLine($"{name}: {DiscoveryStatus(status)}");
            return status == "available" ? 0 : 1;
        }
        if (args is ["provider", "remove", var remove, "--yes"])
        {
            EditTable(paths, modules, t => { if (!Section(t, "providers").Remove(remove)) throw new InvalidDataException("Unknown provider connection."); });
            return 0;
        }
        if (args.Length < 2 || args[1] is not ("add" or "edit") || args.Length > 6 || adapters.Count == 0)
            throw new InvalidDataException("Use provider add|edit NAME TYPE [ENDPOINT [CREDENTIAL]], list, show NAME, test NAME or remove NAME --yes. Adding connections requires the AI profile.");
        var id = args.Length > 2 ? args[2] : Prompt("Connection name", "local");
        if (!WorkflowDesign.Identifier(id)) throw new InvalidDataException("Invalid connection name.");
        var existing = connections.SingleOrDefault(c => c.Key == id);
        var type = args.Length > 3 ? args[3] : Prompt("Provider type (" + string.Join(", ", adapters.Keys) + ")", existing?["type"] ?? adapters.Keys.First());
        if (!adapters.TryGetValue(type, out var adapter)) throw new InvalidDataException("Unknown provider type.");
        var endpoint = args.Length > 4 ? args[4] : (existing?["type"] == type ? existing["base_url"] : null) ?? adapter.type.Endpoint.ToString();
        if (args.Length <= 3 && !Console.IsInputRedirected) endpoint = Prompt("Service endpoint", endpoint);
        var credential = args.Length > 5 ? args[5] : existing?["credential"] ?? id;
        if (!adapter.type.UsesApiKey && args.Length > 5) throw new InvalidDataException("This provider does not accept a credential.");
        EditTable(paths, modules, t =>
        {
            var providers = Section(t, "providers");
            if (providers.ContainsKey(id) != (args[1] == "edit")) throw new InvalidDataException("Use add for a new connection or edit for an existing connection.");
            var table = Section(providers, id);
            table["type"] = type;
            table["base_url"] = endpoint;
            if (adapter.type.UsesApiKey) table["credential"] = credential; else table.Remove("credential");
        });
        if (adapter.type.UsesApiKey) Console.WriteLine($"Store the API key with xin-agent auth login {id}.");
        Console.WriteLine($"Check the connection with xin-agent provider test {id}.");
        if (args.Length <= 3 && !Console.IsInputRedirected)
        {
            if (adapter.type.UsesApiKey && Prompt("Store or replace the credential now? y/N", "n").Equals("y", StringComparison.OrdinalIgnoreCase))
                if (await Execute(["auth", "login", id], modules) != 0) return 1;
            if (Prompt("Verify by listing models? y/N", "n").Equals("y", StringComparison.OrdinalIgnoreCase))
                return await Execute(["provider", "test", id], modules);
        }
        return 0;
    }

    private static async Task<int> Status(InstallPaths paths, IReadOnlyList<IXinModule> modules, bool json)
    {
        string? Service(string key) => Environment.GetEnvironmentVariable("XIN_CLI_" + key) is { Length: > 0 } value ? value : null;
        var report = new Dictionary<string, object?>
        {
            ["Version"] = Service("VERSION"),
            ["Profile"] = Service("PROFILE"),
            ["Service"] = Service("STATE"),
            ["Automatic startup"] = Service("ENABLED"),
            ["Ready"] = false,
            ["Restart pending"] = null,
            ["Address"] = null,
            ["Uptime (s)"] = null,
            ["Memory (MiB)"] = null,
            ["Providers"] = null,
            ["Published workflows"] = null,
            ["Active executions"] = null,
            ["Pending interactions"] = null
        };
        try
        {
            var values = ServerConfiguration.Load(paths, modules, paths.Store);
            ApplyEnvironment(values);
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var address = Validate(cfg, modules);
            report["Address"] = address;
            report["Providers"] = cfg.GetSection("Connections").GetChildren().Count();
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
            { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(2) };
            using var ready = await http.GetAsync("/health/ready");
            if (ready.IsSuccessStatusCode && ready.Headers.TryGetValues("X-Xin-Pid", out var ids) &&
                int.TryParse(ids.SingleOrDefault(), out var pid) && pid > 0 && (Service("STATE") != "active" || Service("PID") == pid.ToString()))
            {
                report["Ready"] = true;
                // Process metrics belong to the managed unit. A foreground listener has no unit PID.
                if (Service("PID") == pid.ToString())
                {
                    using var process = System.Diagnostics.Process.GetProcessById(pid);
                    report["Restart pending"] = new[] { paths.Config, Path.Combine(paths.ConfigDir, "auth.json") }
                        .Any(file => File.GetLastWriteTimeUtc(file) > process.StartTime.ToUniversalTime());
                    report["Uptime (s)"] = (long)(DateTime.Now - process.StartTime).TotalSeconds;
                    report["Memory (MiB)"] = Math.Round(process.WorkingSet64 / 1048576d, 1);

                }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { report["Diagnostic"] = "Run xin-agent doctor for details."; }
        var ledger = Path.Combine(paths.Data, "xin.db");
        try
        {
            if (PrivateFiles.Check(paths.Data, true) && File.Exists(ledger))
            {
                Skills.CheckPath(ledger);
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = ledger, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    SELECT (SELECT count(*) FROM workflow_files),
                           (SELECT count(*) FROM runs WHERE state IN ('queued','running','resuming','suspended','cancelling')),
                           (SELECT count(*) FROM interactions WHERE state='pending') + (SELECT count(*) FROM block_questions WHERE state='pending')
                    """;
                using var row = command.ExecuteReader();
                if (row.Read())
                {
                    report["Published workflows"] = row.GetInt64(0);
                    report["Active executions"] = row.GetInt64(1);
                    report["Pending interactions"] = row.GetInt64(2);
                }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { report["Diagnostic"] = "Run xin-agent doctor for details."; }
        if (json) Console.WriteLine(JsonSerializer.Serialize(report));
        else foreach (var (label, value) in report) Console.WriteLine($"{label,-22}{value ?? "unavailable"}");
        return Equals(report["Ready"], true) ? 0 : 1;
    }

    private static async Task<int> Diagnose(InstallPaths paths, IReadOnlyList<IXinModule> modules)
    {
        var failures = 0;
        void Check(string name, Action check)
        {
            try { check(); Console.WriteLine($"PASS  {name}"); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                failures++;
                Console.WriteLine($"FAIL  {name}: {(e is InvalidDataException or IOException ? e.Message : "Check access, permissions and file integrity.")}");
            }
        }
        IConfiguration? configuration = null;
        Check("Configuration", () =>
        {
            if (!PrivateFiles.Check(paths.ConfigDir, true)) throw new InvalidDataException("Run xin-agent setup.");
            var values = ServerConfiguration.Load(paths, modules, paths.Store);
            ApplyEnvironment(values);
            var proposed = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            Validate(proposed, modules);
            configuration = proposed;
        });
        Check("Credential store", () =>
        {
            if (!PrivateFiles.Check(paths.ConfigDir, true) || paths.Store.Find("server.runner") == null)
                throw new InvalidDataException("Run xin-agent setup.");
        });
        Check("Storage permissions", () =>
        {
            if (!PrivateFiles.Check(paths.Data, true)) throw new InvalidDataException("Data directory missing. Run xin-agent setup.");
        });
        foreach (var name in new[] { "xin.db", "elsa.db" })
        {
            var file = Path.Combine(paths.Data, name);
            if (!File.Exists(file)) { Console.WriteLine($"N/A   {name} has not been created."); continue; }
            Check(name, () => CheckDatabase(file));
        }
        if (configuration != null)
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };
            try
            {
                using var ready = await http.GetAsync(Validate(configuration, modules) + "/health/ready");
                Console.WriteLine(ready.IsSuccessStatusCode && ready.Headers.Contains("X-Xin-Pid") ? "PASS  Service readiness" : "WARN  Service is not ready. Inspect xin-agent logs.");
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
            { Console.WriteLine("WARN  No response from the service. Use xin-agent start or xin-agent run."); }
        }
        Check("Memory", () => Console.WriteLine(File.ReadLines("/proc/meminfo").First(line => line.StartsWith("MemAvailable:"))));
        Check("Disk space", () =>
        {
            var mount = DriveInfo.GetDrives().Where(d => paths.Data.StartsWith(d.Name.TrimEnd('/') + "/") || paths.Data == d.Name)
                .MaxBy(d => d.Name.Length) ?? new DriveInfo("/");
            Console.WriteLine($"{mount.AvailableFreeSpace / 1048576} MiB available on {mount.Name}");
        });
        Console.WriteLine(File.Exists("/usr/bin/bwrap") ? "PASS  Bubblewrap installed" : "WARN  Install bubblewrap for sandbox tools.");
        if (configuration != null)
            foreach (var c in configuration.GetSection("Connections").GetChildren())
            {
                try
                {
                    var verified = await Provider(["provider", "test", c.Key], configuration, paths, modules);
                    Console.WriteLine($"{(verified == 0 ? "PASS" : "FAIL")}  Connection {c.Key}");
                    if (verified != 0) failures++;
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    failures++;
                    Console.WriteLine($"FAIL  Connection {c.Key}: check its endpoint and credential.");
                }
            }
        return failures == 0 ? 0 : 1;
    }

    private static void CheckDatabase(string file)
    {
        Skills.CheckPath(file);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA quick_check";
        if (!Equals(command.ExecuteScalar(), "ok")) throw new InvalidDataException("SQLite integrity check failed. Restore a verified backup.");
        if (Path.GetFileName(file) == "xin.db")
        {
            command.CommandText = "PRAGMA user_version";
            if (Convert.ToInt64(command.ExecuteScalar()) > Xin.Agent.Persistence.Sqlite.RunStore.SupportedSchema)
                throw new InvalidDataException("This ledger requires a newer release. Keep the installed version.");
        }
        if (Path.GetFileName(file) == "elsa.db")
        {
            command.CommandText = "SELECT 1 FROM sqlite_schema WHERE name='__EFMigrationsHistory'";
            if (command.ExecuteScalar() != null) throw new InvalidDataException("Legacy Elsa schema. Keep the previous installation and follow the database migration guide.");
        }
    }

    private static string DiscoveryStatus(string? status) => status switch
    {
        "available" => "Provider reachable. Model discovery succeeded.",
        "authentication_required" => "Credential missing. Run xin-agent auth login with this connection name.",
        "authentication_rejected" => "Access rejected. Check the API key and its model-list permission.",
        "unsupported" => "Model discovery unavailable for this integration. Enter a model identifier in the workflow.",
        _ => "Provider unavailable. Check its endpoint and network connection."
    };
}
