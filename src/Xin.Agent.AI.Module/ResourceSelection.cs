using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Microsoft.Extensions.AI;
using Xin.Agent.Service;

namespace Xin.Agent.AI;

[Activity("Xin")]
public sealed class ChooseBundle : CodeActivity<bool>
{
    internal const string Instructions = "Select a model and optional skill from the supplied catalogue. Return a JSON object with model, skill and tool fields. Use an empty string for no skill. The only permitted tool is service_name.";
    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var prompt = context.GetWorkflowInput<string>("prompt")!;
        var skills = context.GetRequiredService<Skills>();
        var models = context.GetRequiredService<Models>();
        var model = models.Resolve("default");
        var store = context.GetRequiredService<IResourceUse>();
        var run = context.RootRun();
        store.RecordResource(run, model.Resource);
        var catalog = JsonSerializer.Serialize(new { prompt, models = new[] { "default", "review" }, skills = skills.Metadata.Select(s => new { s.Id, s.Description }), tool = "service_name" }, JsonSerializerOptions.Web);
        using var client = new GuardedClient(model.Client, context.GetRequiredService<IResourceAccounting>(), run, model.OutputCap);
        var reply = await client.GetResponseAsync([new ChatMessage(ChatRole.System, Instructions), new ChatMessage(ChatRole.User, catalog)],
            new ChatOptions { ResponseFormat = ChatResponseFormat.Json }, context.CancellationToken);
        var alias = "default";
        var text = prompt;
        try
        {
            using var json = JsonDocument.Parse(reply.Text);
            var selection = json.RootElement;
            Fields.Object(selection, "model", "skill", "tool");
            var candidate = Fields.Text(selection, "model", 64);
            if (candidate is not ("default" or "review") || Fields.Text(selection, "tool", 64) != "service_name")
                throw new ApiError(422, "invalid_resource_selection");
            var skillId = Fields.Text(selection, "skill", 64);
            if (!string.IsNullOrEmpty(skillId))
            {
                var skill = skills.Read(skillId);
                store.RecordResource(run, skill.Resource);
                text = skill.Content + "\n\n" + prompt;
            }
            alias = candidate;
        }
        catch (Exception error) when (error is JsonException or ApiError)
        {
            store.RecordSelectionFallback(run);
        }
        store.RecordResource(run, context.GetRequiredService<Catalog>().Resources.Single(r => r.Type == "tool" && r.Id == "service_name"));
        context.WorkflowExecutionContext.Output["model"] = alias;
        context.WorkflowExecutionContext.Output["prompt"] = text;
        context.SetResult(alias == "review");
    }
}

[Activity("Xin")]
public sealed class PrepareReview : CodeActivity
{
    protected override void Execute(ActivityExecutionContext context)
    {
        var output = context.WorkflowExecutionContext.Output;
        output["prompt"] = "Review this completed work independently.\n" + output["result"];
    }
}
