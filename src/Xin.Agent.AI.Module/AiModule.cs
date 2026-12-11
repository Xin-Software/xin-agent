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
        catalog.Register("tool-loop", "xin-tool-loop-v2");
        catalog.Register("live-agent", "xin-live-agent-v2");
        catalog.Register("classified", "xin-classified-v2");
        catalog.Register("composed", "xin-composed-v2");
        catalog.Register("synthesized-review", "xin-synthesized-review-v2");
        catalog.Register("routed", "xin-routed-v2");
        catalog.Register("parallel-review", "xin-parallel-review-v2");
        catalog.Register("budget-review", "xin-budget-review-v2");
        catalog.Register("chain", "xin-chain-v2");
        catalog.Register("agent", "xin-agent-v2");
        catalog.Register("inference", "xin-inference-v2");
        if (services.Any(s => s.ServiceType == typeof(ILocalToolRunner)))
            catalog.Register("workspace-agent", "xin-workspace-agent-v2");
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
        module.AddWorkflowActivity<CustomInference>(new("Custom Inference", ["text", "model", "tools"], ["done"], ["context"], ["result"], InputSchema: ContextContract.Schema, OutputSchema: ContextResults.Schema));
        module.AddWorkflowActivity<CustomAgent>(new("Custom Agent", ["text", "model", "tools"], ["done"], ["context"], ["result"], InputSchema: ContextContract.Schema, OutputSchema: ContextResults.Schema));
        module.AddWorkflowActivity<CreateContext>(new("Create Context", ["text"], ["done"], ["text"], ["context"], InputSchema: System.Text.Json.JsonSerializer.SerializeToElement(new { type = "string" }), OutputSchema: ContextContract.Schema));
        module.AddWorkflowActivity<AppendContext>(new("Append Context", ["text"], ["done"], ["context"], ["context"], InputSchema: AppendContext.InputSchema, OutputSchema: ContextContract.Schema));
        module.AddWorkflowActivity<SelectContext>(new("Select Context", ["text"], ["done"], ["context"], ["context"], InputSchema: SelectContext.InputSchema, OutputSchema: ContextContract.Schema));
        module.AddWorkflowActivity<ManagedInference>(new("Managed Inference", ["text", "model", "schema"], ["done"], ["prompt"], ["result"]));
        module.AddWorkflowActivity<AuthoredAgent>(new("Managed Agent", ["text", "model", "tools", "memory", "schema"], ["done"], ["task"], ["result"]));
        module.AddWorkflowActivity<IntelligentDispatch>(new("Intelligent Dispatch", ["text", "model", "tools"], ["done"], ["prompt"], ["result"]));
    }
}
