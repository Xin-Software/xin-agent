using Xin.Agent.Core;
using Microsoft.Extensions.Configuration;
using Elsa.Features.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Xin.Agent.Workflows;

public interface IXinModule
{
    void Configure(IServiceCollection services, Catalog catalog, string stateDirectory, IConfiguration config);
    void RegisterActivities(IModule elsa);
}

// Settings are projected onto the same IConfiguration keys used by embedded hosts.
public sealed record ModuleSetting(string Key, string Type, string Description, string[]? Choices = null, string? DefaultValue = null);
public interface IConfigurableModule
{
    string Section { get; }
    IReadOnlyDictionary<string, ModuleSetting> Settings { get; }
    void ValidateConfiguration(IConfiguration configuration) { }
}

public interface IProviderConfiguration
{
    void ValidateConnections(IConfiguration configuration);
}
