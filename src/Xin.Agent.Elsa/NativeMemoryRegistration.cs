using System.Text.Json;
using Elsa.Extensions;
using Elsa.Features.Services;
using Elsa.Features.Abstractions;
using Elsa.Features.Attributes;
using Elsa.Workflows.Runtime.Features;
using Elsa.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xin.Agent.Core;

namespace Xin.Agent.Workflows;

public static class NativeMemoryRegistration
{
    public static void AddNativeMemoryTypes(this IModule module)
    {
        module.Configure<NativeMemoryFeature>();
        module.AddTypeAlias<OperationalValue<JsonElement>?>("XinOperationalSlot");
        module.Services.Configure<Elsa.Common.Serialization.SerializationTypeOptions>(options =>
        {
            options.AddTypeAlias<OperationalValue<JsonElement>?>("XinOperationalSlot");
            options.AddTypeAlias<OperationalValue<JsonElement>>("XinOperationalValue");
            options.AddTypeAlias<OperationalStorageDriver>("XinOperationalStorage");
        });
    }

    // Call after native feature registration so the strict manager is authoritative.
    public static void UseNativeMemoryPersistence(this IServiceCollection services)
    {
        services.AddStorageDriver<OperationalStorageDriver>();
        services.Replace(ServiceDescriptor.Scoped<IVariablePersistenceManager, OperationalVariablePersistence>());
    }
}

[DependsOn(typeof(WorkflowRuntimeFeature))]
public sealed class NativeMemoryFeature(IModule module) : FeatureBase(module)
{
    public override void Apply() => Services.UseNativeMemoryPersistence();
}
