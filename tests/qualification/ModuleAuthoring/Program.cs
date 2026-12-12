using Xin.Agent.Hosting;
using Xin.Agent.Workflows;
using Qualification;

List<IXinModule> modules = args.Contains("--pause-background-completion") ? [new ManifestModule(false, false, false), new BackgroundResumeGate()]
    : args.Contains("--crash-background-receipt") ? [new ManifestModule(false, false, false), new BackgroundReceiptCrash()]
    : args.Contains("--crash-delivery") ? [new DeliveryCrash()]
    : args.Contains("--omit") ? []
    : [new ManifestModule(args.Contains("--grant"), args.Contains("--unsupported"), args.Contains("--unsupported-attribute"))];
if (args.Contains("--ai")) modules.Add(new Xin.Agent.AI.AiModule());
if (args.Contains("--completion-probe")) modules.Add(new CompletionProbe());
if (args.Contains("--fail-native-save")) modules.Add(new PersistenceFailure());
if (args.Contains("--history-probe")) modules.Add(new HistoryProbe());
if (args.Contains("--persistence-probe")) modules.Add(new PersistenceProbe(args));
await HostApplication.RunAsync(args.FirstOrDefault() == "--admin" ? args : [], modules: modules);
