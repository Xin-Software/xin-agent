using Microsoft.Extensions.Configuration;
using Elsa.Features.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Xin.Agent.Service;

public interface IXinModule
{
    void Configure(IServiceCollection services, Catalog catalog, string stateDirectory, IConfiguration config);
    void RegisterActivities(IModule elsa);
}
