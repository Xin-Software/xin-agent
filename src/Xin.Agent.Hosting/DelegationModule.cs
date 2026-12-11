using Xin.Agent.Core;
using Xin.Agent.Workflows;
using Xin.Agent.Persistence.Sqlite;
using Elsa.Extensions;
using Elsa.Features.Services;

namespace Xin.Agent.Hosting;

public interface IHttpModule
{
    void MapEndpoints(WebApplication app);
}

public sealed class DelegationModule : IXinModule, IConfigurableModule, IHttpModule
{
    public string Section => "delegation";
    public IReadOnlyDictionary<string, ModuleSetting> Settings { get; } = new Dictionary<string, ModuleSetting>
    {
        ["credential"] = new("Delegation:Credential", "credential", "External service credential reference"),
        ["contract"] = new("XIN_EXTERNAL_CONTRACT", "string", "External service contract path"),
    };

    public void Configure(IServiceCollection services, Catalog catalog, string stateDirectory, IConfiguration config)
    {
        Delegation? endpoint = null;
        var path = config["XIN_EXTERNAL_CONTRACT"];
        if (path != null)
        {
            endpoint = new Delegation(path, catalog.Secrets, config);
            catalog.AddResource(new("endpoint", "delegation", 1, endpoint.Revision, "Configured task service"));
            catalog.Register("delegate", "xin-delegate-v2");
            services.AddSingleton(_ => endpoint);
            services.AddSingleton(sp => new ResumeInput("delegate", sp.GetRequiredService<RunStore>().DelegatedResult, "Wait for delegation", sp.GetRequiredService<RunStore>().HasDelegatedResult));
        }
        services.AddSingleton<IExecutionMaintenance>(sp => new ExternalPolling(sp.GetRequiredService<RunStore>(),
            endpoint, sp.GetRequiredService<ILogger<DelegationModule>>()));
    }

    public void RegisterActivities(IModule elsa)
    {
        if (elsa.Services.Any(s => s.ServiceType == typeof(Delegation)))
        {
            elsa.AddAuthorableActivity<StartDelegation>();
            elsa.AddWorkflowActivity<WaitForDelegation>(new("Wait for delegation", [], ["done"], [], ["result"],
                InputSchema: System.Text.Json.JsonSerializer.SerializeToElement(new { type = "null" }),
                OutputSchema: System.Text.Json.JsonSerializer.SerializeToElement(new { type = "string" })));
        }
    }

    public void MapEndpoints(WebApplication app)
    {
        app.MapGet("/v1/runs/{id}/external", (HttpContext ctx, RunStore db, string id) => db.ExternalStatus(Protocol.Owner(ctx), id));
        var endpoint = app.Services.GetService<Delegation>();
        if (endpoint == null) return;
        app.MapPost("/v1/runs/{id}/external/cancel", (HttpContext ctx, RunStore db, string id) => endpoint.Cancel(ctx, db, id));
        app.MapPost("/v1/runs/{id}/external/input", (HttpContext ctx, RunStore db, string id) => endpoint.Respond(ctx, db, id));
    }

    private sealed class ExternalPolling(RunStore store, Delegation? endpoint, ILogger logger) : IExecutionMaintenance
    {
        public async Task PollAsync(CancellationToken cancellationToken)
        {
            if (store.DueExternal() is not { } external) return;
            if (endpoint?.Revision != external.Revision)
            {
                store.Observe(external.Run, "uncertain");
                return;
            }
            try { await endpoint.Poll(store, external.Run, external.Id, cancellationToken); }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested &&
                e is HttpRequestException or InvalidOperationException or TaskCanceledException or InvalidDataException or System.Text.Json.JsonException or ApiError)
            { logger.LogWarning("Status unavailable for run {RunId}", external.Run.RunId); }
        }
    }
}
