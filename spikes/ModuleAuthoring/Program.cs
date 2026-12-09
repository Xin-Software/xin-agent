using Qualification;
using Xin.Agent.Service;

await HostApplication.RunAsync([], modules: args.Contains("--omit") ? [] : [new ManifestModule(args.Contains("--grant"))]);
