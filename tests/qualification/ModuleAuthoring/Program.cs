using Xin.Agent.Hosting;
using Qualification;

await HostApplication.RunAsync(args.FirstOrDefault() == "--admin" ? args : [], modules: args.Contains("--crash-delivery") ? [new DeliveryCrash()] : args.Contains("--omit") ? [] : [new ManifestModule(args.Contains("--grant"), args.Contains("--unsupported"), args.Contains("--unsupported-attribute"))]);
