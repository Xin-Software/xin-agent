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
        ["commands"] = new("XIN_COMMANDS", "string", "Command catalogue path"),
        ["network"] = new("XIN_NETWORK", "string", "Network access ceiling", ["none", "whitelist", "yes"]),
        ["network_targets"] = new("XIN_NETWORK_TARGETS", "string", "Allowed egress endpoints"),
    };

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
        if (!workspace) return;
        services.AddSingleton(new LocalTools(path, stateDirectory, catalog, config));
        services.AddSingleton<ILocalToolRunner>(sp => sp.GetRequiredService<LocalTools>());
        if (commandsEnabled) catalog.Register("local", "xin-local-v1");
    }

    public void RegisterActivities(IModule elsa)
    {
        if (elsa.Services.Any(s => s.ImplementationInstance is LocalTools local && local.CommandsEnabled))
            elsa.AddActivity<LocalTool>();
    }
}
