using Xin.Agent.Core;
using Xin.Agent.Workflows;
using Microsoft.Extensions.Configuration;
using Elsa.Extensions;
using Elsa.Features.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Xin.Agent.Tools;

public sealed class LocalToolsModule : IXinModule, IConfigurableModule
{

    public string Section => "local_tools";
    public IReadOnlyDictionary<string, ModuleSetting> Settings { get; } = new Dictionary<string, ModuleSetting>
    {
        ["workspace"] = new("XIN_WORKSPACE_TOOLS", "string", "Enable read-only workspace tools", ["read"]),
        ["memory_mib"] = new("Sandbox:MemoryMiB", "integer", "External tool process address-space ceiling in MiB (32–2048)"),
        ["cpu_seconds"] = new("Sandbox:CpuSeconds", "integer", "External tool per-process CPU ceiling (1–30 seconds)"),
        ["processes"] = new("Sandbox:Processes", "integer", "External tool process limit (4–128)"),
        ["temporary_mib"] = new("Sandbox:TemporaryMiB", "integer", "External tool temporary filesystem ceiling in MiB (1–32)"),
        ["commands"] = new("XIN_COMMANDS", "string", "Command catalogue path"),
        ["network"] = new("XIN_NETWORK", "string", "Network access ceiling", ["none", "whitelist", "yes"]),
        ["network_targets"] = new("XIN_NETWORK_TARGETS", "string", "Allowed egress endpoints"),
    };

    public void ValidateConfiguration(IConfiguration configuration) => SandboxLimits.From(configuration);

    public void Configure(IServiceCollection services, Catalog catalog, string stateDirectory, IConfiguration config)
    {
        var path = config["XIN_COMMANDS"];
        var commandsEnabled = path != null;
        var workspace = config["XIN_WORKSPACE_TOOLS"] switch
        {
            "read" => true,
            null => commandsEnabled || string.Equals(config["Modules:local_tools:Enabled"], "true", StringComparison.OrdinalIgnoreCase),
            _ => throw new InvalidDataException("XIN_WORKSPACE_TOOLS accepts read")
        };
        foreach (var tool in ToolRegistry.Load(stateDirectory, catalog.Secrets, SandboxLimits.From(config)).Cast<IRegisteredTool>().Concat(WorkspaceTools.Load(stateDirectory, catalog)))
        {
            if (Environment.UserName == "root" || tool is ToolPackage && (!File.Exists("/usr/bin/bwrap") || !File.Exists("/usr/bin/prlimit")))
                throw new InvalidDataException("Registered tools require Bubblewrap, prlimit and a non-root service account.");
            catalog.AddResource(tool.Resource, requiresExplicitGrant: true);
            catalog.RegisterTool(tool.Resource.Id);
            services.AddSingleton<IRegisteredTool>(tool);
        }
        if (workspace)
        {
            var localTools = new LocalTools(path, stateDirectory, catalog, config);
            services.AddSingleton(localTools);
            foreach (var tool in localTools.Capabilities)
            {
                catalog.RegisterTool(tool.Binding);
                services.AddSingleton(tool);
            }
            services.AddSingleton<ILocalToolRunner>(sp => sp.GetRequiredService<LocalTools>());
            if (commandsEnabled) catalog.Register("local", "xin-local-v2");
        }
        if (services.Any(s => s.ImplementationInstance is ToolPackage or ProcessTool))
        {
            foreach (var store in new[] { false, true })
            {
                var artifact = new ArtifactTool(catalog.Secrets, store);
                catalog.AddResource(artifact.Resource, requiresExplicitGrant: true);
                catalog.RegisterTool(artifact.Resource.Id);
                services.AddSingleton<IRegisteredTool>(artifact);
            }
            var policy = SandboxLimits.From(config);
            var fingerprint = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(policy)));
            catalog.AddResource(new("sandbox", "external-process", 1, fingerprint, "Resource ceilings for registered processes") { Capabilities = policy });
        }
    }

    public void RegisterActivities(IModule elsa)
    {
        elsa.AddAuthorableActivity<InvokeTool>();
        if (elsa.Services.Any(s => s.ImplementationInstance is LocalTools local && local.CommandsEnabled))
            elsa.AddAuthorableActivity<LocalTool>();
    }
}
