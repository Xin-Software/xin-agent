using Microsoft.Extensions.Configuration;
using Elsa.Extensions;
using Elsa.Features.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Xin.Agent.Service;

public sealed class LocalToolsModule : IXinModule
{
    private bool commandsEnabled;
    public void Configure(IServiceCollection services, Catalog catalog, string stateDirectory, IConfiguration config)
    {
        var path = config["XIN_COMMANDS"];
        commandsEnabled = path != null;
        var workspace = config["XIN_WORKSPACE_TOOLS"] switch
        {
            "read" => true,
            null => commandsEnabled,
            _ => throw new InvalidDataException("XIN_WORKSPACE_TOOLS accepts read")
        };
        if (!workspace) return;
        services.AddSingleton(new LocalTools(path, stateDirectory, catalog, config));
        if (commandsEnabled) catalog.Register("local", "xin-local-v1");
    }

    public void RegisterActivities(IModule elsa)
    {
        if (commandsEnabled) elsa.AddActivity<LocalTool>();
    }
}
