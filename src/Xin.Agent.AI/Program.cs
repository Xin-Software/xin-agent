using Elsa.Extensions;
using Microsoft.Extensions.AI;
using Xin.Agent.AI;
using Xin.Agent.Service;

var mode = Environment.GetEnvironmentVariable("XIN_PROVIDER") ?? "fixture";
if (mode is not ("fixture" or "openai" or "ollama")) throw new InvalidOperationException("Unknown XIN_PROVIDER");
Catalog.Register("tool-loop", "xin-tool-loop-v1");
Catalog.Register("live-agent", "xin-live-agent-v1");
Catalog.Register("classified", "xin-classified-v1");
Catalog.Register("composed", "xin-composed-v1");
Catalog.Register("synthesized-review", "xin-synthesized-review-v1");
Catalog.Register("routed", "xin-routed-v1");
Catalog.Register("parallel-review", "xin-parallel-review-v1");
Catalog.Register("budget-review", "xin-budget-review-v1");
Catalog.Register("chain", "xin-chain-v1");
Catalog.Register("agent", "xin-agent-v1");
Catalog.Register("inference", "xin-inference-v1");
using var models = new Models(mode);
await HostApplication.RunAsync(args, module =>
{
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
    module.Services.AddSingleton(models);
    module.Services.AddSingleton<IWorkflowModel, WorkflowModel>();
    module.Services.AddSingleton(models.Resolve("default").Client);
});
