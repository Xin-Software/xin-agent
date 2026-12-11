using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.DependencyInjection;
using Xin.Agent.Core;

namespace Xin.Agent.Workflows;

// Integration receipts stay in their existing durable inbox. Elsa owns the waiting bookmark.
public abstract class ReceiptWait : WorkflowBlock
{
    public const string BookmarkName = "Xin.IntegrationReceipt";
    protected abstract string Source { get; }

    protected override ValueTask<bool> Defer(ActivityExecutionContext context, WorkflowRow row, string input)
    {
        _ = context.GetServices<ResumeInput>().Single(s => s.Workflow == Source);
        context.CreateBookmark(new CreateBookmarkArgs { BookmarkName = BookmarkName, Callback = ResumeReceipt });
        return ValueTask.FromResult(true);
    }

    private async ValueTask ResumeReceipt(ActivityExecutionContext context)
    {
        var source = context.GetServices<ResumeInput>().Single(s => s.Workflow == Source);
        if (!source.Ready(context.ExecutionRunId())) throw new InvalidOperationException("Missing durable integration receipt.");
        await Follow(context, Row(context), JsonSerializer.Serialize(source.Read(context.ExecutionRunId())), ["done"]);
    }
}

[Activity("Xin")]
public sealed class WaitForEvent : ReceiptWait
{
    protected override string Source => "wait-event";
}
