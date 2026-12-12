using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Elsa.Features.Abstractions;
using Elsa.Features.Attributes;
using Elsa.Features.Services;
using Elsa.Workflows;
using Elsa.Workflows.CommitStates;
using Elsa.Workflows.CommitStates.Strategies;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Options;
using Elsa.Workflows.LogPersistence;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xin.Agent.Core;
using Xin.Agent.Workflows;

namespace Qualification;

// Qualification-only decorators: no changed commit boundaries or scheduler.
internal sealed class PersistenceProbe(string[] arguments) : IXinModule
{
    public void Configure(IServiceCollection services, Catalog catalog, string stateDirectory, IConfiguration config)
    {
        services.AddSingleton(new ProbeSettings(Path.Combine(stateDirectory, "native-persistence.jsonl"), arguments));
        if (arguments.Contains("--commit-activity")) services.Configure<CommitStateOptions>(o => o.DefaultWorkflowCommitStrategy = new ActivityExecutedWorkflowStrategy());
    }
    public void RegisterActivities(IModule module) => module.Configure<PersistenceProbeFeature>(feature => { feature.ExcludeLogs = arguments.Contains("--logs-exclude"); feature.DefaultDriver = arguments.Contains("--default-driver"); });
}

internal sealed record ProbeSettings(string Path, string[] Arguments)
{
    private readonly object sync = new();
    public void Record(object sample) { lock (sync) File.AppendAllText(Path, JsonSerializer.Serialize(sample) + "\n"); }
}

[DependsOn(typeof(NativeMemoryFeature))]
internal sealed class PersistenceProbeFeature(IModule module) : FeatureBase(module)
{
    public bool ExcludeLogs { get; set; }
    public bool DefaultDriver { get; set; }
    public override void Apply()
    {
        Services.PostConfigure<ManagementOptions>(o => o.LogPersistenceMode = ExcludeLogs ? LogPersistenceMode.Exclude : LogPersistenceMode.Include);
        if (DefaultDriver) Services.Replace(ServiceDescriptor.Scoped<IStorageDriverManager, DefaultDriverComparison>());
        Decorate<ICommitStateHandler>();
        Decorate<IVariablePersistenceManager>();
        Decorate<IWorkflowStateSerializer>();
        Decorate<IWorkflowInstanceStore>();
    }
    private void Decorate<T>() where T : class
    {
        var descriptor = Services.Last(d => d.ServiceType == typeof(T));
        Services.Replace(new ServiceDescriptor(typeof(T), sp =>
        {
            var instance = descriptor.ImplementationInstance ?? descriptor.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!);
            var proxy = DispatchProxy.Create<T, PersistenceTiming<T>>();
            ((PersistenceTiming<T>)(object)proxy).Initialize((T)instance, sp.GetRequiredService<ProbeSettings>());
            return proxy;
        }, descriptor.Lifetime));
    }
}

public class PersistenceTiming<T> : DispatchProxy where T : class
{
    private T target = null!;
    private ProbeSettings settings = null!;
    internal void Initialize(T instance, ProbeSettings options) { target = instance; settings = options; }
    protected override object? Invoke(MethodInfo? method, object?[]? arguments)
    {
        var args = arguments ?? [];
        var context = args.OfType<WorkflowExecutionContext>().FirstOrDefault();
        var clock = Stopwatch.StartNew();
        var allocated = GC.GetTotalAllocatedBytes(false);
        var collections = Enumerable.Range(0, 3).Select(GC.CollectionCount).ToArray();
        var reason = typeof(T) == typeof(ICommitStateHandler) ? new StackTrace().GetFrames().Select(f => f.GetMethod()?.DeclaringType?.FullName)
            .FirstOrDefault(n => n != null && (n.Contains("WorkflowRunner+") || n.Contains("ActivityInvokerMiddleware+") || n.Contains("ActivitySchedulerMiddleware+"))) : null;
        void Record(object? result, bool failed)
        {
            clock.Stop();
            settings.Record(new
            {
                service = typeof(T).Name,
                method = method!.Name,
                run = context?.Id,
                reason,
                failed,
                elapsedMs = clock.Elapsed.TotalMilliseconds,
                allocatedBytes = GC.GetTotalAllocatedBytes(false) - allocated,
                heapBytes = GC.GetTotalMemory(false),
                collections = Enumerable.Range(0, 3).Select(i => GC.CollectionCount(i) - collections[i]).ToArray(),
                variables = context?.ActivityExecutionContexts.Sum(c => c.Variables.Count()),
                resultBytes = result is string text ? System.Text.Encoding.UTF8.GetByteCount(text) : result is byte[] bytes ? bytes.Length : (int?)null
            });
        }
        try
        {
            var result = method!.Invoke(target, args);
            if (result is Task task)
            {
                if (method.ReturnType.IsGenericType)
                    return typeof(PersistenceTiming<T>).GetMethod(nameof(ObserveResult), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(method.ReturnType.GenericTypeArguments[0]).Invoke(null, [result, (Action<object?, bool>)Record]);
                return Observe(task, Record);
            }
            Record(result, false);
            return result;
        }
        catch (TargetInvocationException error) when (error.InnerException != null)
        {
            Record(null, true);
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }
    private static async Task Observe(Task task, Action<object?, bool> record)
    {
        try { await task; record(null, false); } catch { record(null, true); throw; }
    }
    private static async Task<TResult> ObserveResult<TResult>(Task<TResult> task, Action<object?, bool> record)
    {
        try { var result = await task; record(result, false); return result; } catch { record(null, true); throw; }
    }
}

// Controlled happy-path comparison only, never registered by the production host.
internal sealed class DefaultDriverComparison(IEnumerable<IStorageDriver> drivers) : IStorageDriverManager
{
    private readonly StorageDriverManager native = new(drivers);
    public IStorageDriver? Get(Type type) => type == typeof(OperationalStorageDriver)
        ? new DefaultOperationalDriver(native.Get(typeof(WorkflowInstanceStorageDriver))!, native.Get(typeof(OperationalStorageDriver))!)
        : native.Get(type);
    public IEnumerable<IStorageDriver> List() => native.List();
}
internal sealed class DefaultOperationalDriver(IStorageDriver native, IStorageDriver strict) : IStorageDriver
{
    public double Priority => 0;
    public IEnumerable<string> Tags => strict.Tags;
    public ValueTask WriteAsync(string id, object value, StorageDriverContext context) => native.WriteAsync(id, value, context);
    public ValueTask<object?> ReadAsync(string id, StorageDriverContext context) => native.ReadAsync(id, context);
    public ValueTask DeleteAsync(string id, StorageDriverContext context) => strict.DeleteAsync(id, context);
}
