using Xin.Agent.AI;
using Xin.Agent.Service;

await HostApplication.RunAsync(args, modules: [new LocalToolsModule(), new DelegationModule(), new AiModule()]);
