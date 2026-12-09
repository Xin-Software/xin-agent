using Xin.Agent.Tools;
using Xin.Agent.Hosting;
using Xin.Agent.AI;

await HostApplication.RunAsync(args, modules: [new LocalToolsModule(), new DelegationModule(), new AiModule()]);
