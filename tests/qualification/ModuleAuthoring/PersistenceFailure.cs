using Elsa.Features.Abstractions;
using Elsa.Features.Attributes;
using Elsa.Features.Services;
using Elsa.Workflows;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xin.Agent.Core;
using Xin.Agent.Workflows;

namespace Qualification;

// Fault injection only: exercise the real native commit transaction and strict converter.
internal sealed class PersistenceFailure : IXinModule
{
    public void Configure(IServiceCollection services, Catalog catalog, string stateDirectory, IConfiguration config) =>
        services.AddSingleton(new PersistenceFailureSettings(Path.Combine(stateDirectory, "fail-save")));
    public void RegisterActivities(IModule module) => module.Configure<PersistenceFailureFeature>();
}
internal sealed record PersistenceFailureSettings(string Marker);
[DependsOn(typeof(NativeMemoryFeature))]
internal sealed class PersistenceFailureFeature(IModule module) : FeatureBase(module)
{
    public override void Apply() => Services.Replace(ServiceDescriptor.Scoped<IStorageDriverManager, FailingStorageManager>());
}
internal sealed class FailingStorageManager(IEnumerable<IStorageDriver> drivers, PersistenceFailureSettings settings) : IStorageDriverManager
{
    private readonly StorageDriverManager native = new(drivers);
    public IEnumerable<IStorageDriver> List() => native.List();
    public IStorageDriver? Get(Type type) => type == typeof(OperationalStorageDriver)
        ? new FailingStorageDriver(native.Get(type)!, settings) : native.Get(type);
}
internal sealed class FailingStorageDriver(IStorageDriver native, PersistenceFailureSettings settings) : IStorageDriver
{
    public double Priority => native.Priority;
    public IEnumerable<string> Tags => native.Tags;
    public ValueTask<object?> ReadAsync(string id, StorageDriverContext context) => native.ReadAsync(id, context);
    public ValueTask DeleteAsync(string id, StorageDriverContext context) => native.DeleteAsync(id, context);
    public ValueTask WriteAsync(string id, object value, StorageDriverContext context)
    {
        if (id == "xin.value.ports.array.done" && File.Exists(settings.Marker))
        {
            File.WriteAllText(settings.Marker + ".observed", id);
            return native.WriteAsync(id, Activator.CreateInstance(value.GetType())!, context);
        }
        return native.WriteAsync(id, value, context);
    }
}
