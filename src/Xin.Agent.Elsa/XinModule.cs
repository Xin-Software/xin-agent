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
