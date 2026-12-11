using Xin.Agent.Hosting;
using Qualification;

await HostApplication.RunAsync(args.FirstOrDefault() == "--admin" ? args : [], modules: args.Contains("--pause-background-completion") ? [new ManifestModule(false, false, false), new BackgroundResumeGate()] : args.Contains("--crash-background-receipt") ? [new ManifestModule(false, false, false), new BackgroundReceiptCrash()] : args.Contains("--crash-delivery") ? [new DeliveryCrash()] : args.Contains("--omit") ? [] : [new ManifestModule(args.Contains("--grant"), args.Contains("--unsupported"), args.Contains("--unsupported-attribute"))]);
