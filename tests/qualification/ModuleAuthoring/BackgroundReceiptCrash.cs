using System.Diagnostics;
using Elsa.Features.Abstractions;
using Elsa.Features.Attributes;
using Elsa.Features.Services;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xin.Agent.Core;
using Xin.Agent.Workflows;

namespace Qualification;

internal sealed class BackgroundReceiptCrash : IXinModule
{
    public void Configure(IServiceCollection services, Catalog catalog, string stateDirectory, IConfiguration config) { }
    public void RegisterActivities(IModule module) => module.Configure<ReceiptCrashFeature>();
}

[DependsOn(typeof(WorkflowRuntimeFeature))]
internal sealed class ReceiptCrashFeature(IModule module) : FeatureBase(module)
{
    public override void Apply() => Services.Replace(ServiceDescriptor.Scoped<IBookmarkQueue, CrashAfterReceipt>());
}

// Persist the genuine native completion, then lose the process before it can be delivered.
internal sealed class CrashAfterReceipt(IBookmarkQueueStore store) : IBookmarkQueue
{
    public async Task EnqueueAsync(NewBookmarkQueueItem item, CancellationToken cancellationToken = default)
    {
        await store.AddAsync(new BookmarkQueueItem
        {
            Id = Guid.NewGuid().ToString("N"),
            WorkflowInstanceId = item.WorkflowInstanceId,
            BookmarkId = item.BookmarkId,
            Options = item.Options,
            CreatedAt = DateTimeOffset.UtcNow
        }, cancellationToken);
        Process.GetCurrentProcess().Kill();
        await Task.Delay(Timeout.Infinite, cancellationToken);
    }
}
