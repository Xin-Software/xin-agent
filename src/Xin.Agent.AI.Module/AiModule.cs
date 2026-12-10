using Xin.Agent.Core;
using Xin.Agent.Workflows;
using Microsoft.Extensions.Configuration;
using Elsa.Extensions;
using Elsa.Features.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Xin.Agent.AI;

public sealed class AiModule(params IInferenceProvider[] additionalProviders) : IXinModule, IProviderConfiguration
{
    private IInferenceProvider[] Providers(ProtectedValues secrets, IConfiguration config) =>
        [new FixtureProvider(), new OpenAIProvider(secrets, config), new OllamaProvider(config), .. additionalProviders];

    public IEnumerable<ProviderSetup> DescribeProviders(IConfiguration configuration) =>
        Providers(new(), configuration).OfType<INamedInferenceProvider>().Select(p => new ProviderSetup(p.Id, p.DefaultEndpoint, p.UsesApiKey));

    public async Task<object> TestConnection(IConfiguration configuration, string name, ProtectedValues secrets)
    {
        using var connections = new ProviderConnections(configuration, Providers(secrets, configuration), secrets);
        return await connections.List(name, true, CancellationToken.None);
    }

    public void ValidateConnections(IConfiguration configuration)
    {
        using var connections = new ProviderConnections(configuration, Providers(new(), configuration), new());
    }

    public void Configure(IServiceCollection services, Catalog catalog, string stateDirectory, IConfiguration config)
    {
        var mode = config["XIN_PROVIDER"] ?? "fixture";
        catalog.Secrets.Register(config["OPENAI_API_KEY"]);
        catalog.Register("tool-loop", "xin-tool-loop-v1");
        catalog.Register("live-agent", "xin-live-agent-v1");
        catalog.Register("classified", "xin-classified-v1");
        catalog.Register("composed", "xin-composed-v1");
        catalog.Register("synthesized-review", "xin-synthesized-review-v1");
        catalog.Register("routed", "xin-routed-v1");
        catalog.Register("parallel-review", "xin-parallel-review-v1");
        catalog.Register("budget-review", "xin-budget-review-v1");
        catalog.Register("chain", "xin-chain-v1");
        catalog.Register("agent", "xin-agent-v1");
        catalog.RegisterLegacyCall("inference", "xin-inference-v1", ["model/default"]);
        catalog.Register("inference", "xin-inference-v1");
        if (services.Any(s => s.ServiceType == typeof(ILocalToolRunner)))
            catalog.Register("workspace-agent", "xin-workspace-agent-v1");
        catalog.EnableSessionModel("agent");
        catalog.EnableSessionModel("workspace-agent");
        LegacyActivities.Register(catalog);
        var serviceName = new NativeTool(new("tool", "service_name", 1, "v1", "Read the service name"),
            new("object", []), new("string"), "none", "none", (_, run, ledger, _) => Task.FromResult(ledger.ServiceName(run)));
        catalog.AddResource(serviceName.Resource);
        catalog.RegisterTool(serviceName.Resource.Id);
        services.AddSingleton<IRegisteredTool>(serviceName);
        var providers = Providers(catalog.Secrets, config);
        var connections = new ProviderConnections(config, providers, catalog.Secrets);
        connections.Register(catalog);
        services.AddSingleton(_ => connections);
        services.AddSingleton<IModelDiscovery>(sp => sp.GetRequiredService<ProviderConnections>());
        var models = new Models(mode, catalog, config, providers);
        services.AddSingleton(_ => models);
        services.AddSingleton<WorkflowModel>();
        services.AddSingleton<IWorkflowModel>(sp => sp.GetRequiredService<WorkflowModel>());
    }

    public void RegisterActivities(IModule module)
    {
        module.AddWorkflowActivity<AuthoredAgent>(new("Agent", ["text", "model", "tools", "memory", "schema"], ["done"], ["task"], ["result"]));
        module.AddWorkflowActivity<AuthoredInference>(new("Inference", ["text", "model", "tools", "memory", "schema"], ["done"], ["prompt"], ["result"]));
        module.AddActivity<Agent>();
        module.AddActivity<ApprovalAgent>();
        module.AddActivity<ProposeTool>();
        module.AddActivity<ExecuteTool>();
        module.AddActivity<CompleteTool>();
        module.AddActivity<Inference>();
        module.AddActivity<SelectResources>();
        module.AddActivity<ChooseBundle>();
        module.AddActivity<PrepareReview>();
        module.AddActivity<CollectResults>();
    }
}
