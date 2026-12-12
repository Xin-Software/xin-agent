using Elsa.Common.Multitenancy;
using Elsa.Features.Abstractions;
using Elsa.Features.Attributes;
using Elsa.Features.Services;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Distributed;
using Elsa.Workflows.Runtime.Distributed.Features;
using Elsa.Workflows.Runtime.Features;
using Medallion.Threading;

namespace Xin.Agent.Hosting;

// Only the native processing throttle changes. Native durable queue processing,
// tenant locking, bounded wake signals and periodic recovery remain unchanged.
[DependsOn(typeof(DistributedRuntimeFeature))]
internal sealed class CompletionWorkerFeature(IModule module) : FeatureBase(module)
{
    public override void Configure() => Module.Configure<WorkflowRuntimeFeature>(runtime =>
        runtime.BookmarkQueueWorker = services => ActivatorUtilities.CreateInstance<CompletionWorker>(services));
}

internal sealed class CompletionWorker(
    IDistributedLockProvider locks, IBookmarkQueueSignaler signaler,
    IServiceScopeFactory scopes, ILogger<DistributedBookmarkQueueWorker> logger,
    IConfiguration configuration, ITenantScopeFactory? tenants = null, ITenantAccessor? accessor = null)
    : DistributedBookmarkQueueWorker(locks, signaler, scopes, logger, tenants, accessor, Throttle(configuration))
{
    private static TimeSpan Throttle(IConfiguration configuration)
    {
        var value = configuration["XIN_BOOKMARK_THROTTLE_MS"] ?? "0";
        if (!int.TryParse(value, out var milliseconds) || milliseconds is < 0 or > 500)
            throw new InvalidOperationException("XIN_BOOKMARK_THROTTLE_MS must be between 0 and 500.");
        return TimeSpan.FromMilliseconds(milliseconds);
    }
}
