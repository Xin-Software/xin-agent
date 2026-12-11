using Xin.Agent.Core;
using Xin.Agent.Workflows;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Xin.Agent.AI;

internal sealed class WorkflowModel(Catalog catalog, Models models, ProviderConnections connections, Skills skills, ISessionStore sessions, IResourceUse resources, IResourceAccounting accounting, IEnumerable<AgentTool> registrations, IEnumerable<IRegisteredTool> registeredTools) : IWorkflowModel
{
    private readonly Dictionary<string, AgentTool> toolsByGrant = registrations.Concat(registeredTools.Select(tool => new AgentTool(tool.Binding, tool.Resource.Type, tool.Resource.Id, c => new RegisteredFunction(tool, c)))).ToDictionary(t => t.Grant);

    public async Task<string> Invoke(
        WorkflowRow row,
        string prompt,
        ActivityExecutionContext context
    )
    {
        var run = context.ExecutionRunId();
        using var client = OpenClient(row, run, context);
        var messages = Messages(row, prompt, run);
        string result;
        if (row.Kind == "Managed Inference")
        {
            var response = await client.GetResponseAsync(messages, cancellationToken: OperationTokens.Token(context));
            if (response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Any())
                throw ValueSchema.Error("response", "Managed Inference does not execute function calls.");
            result = response.Text;
        }
        else
        {
            var tools = new List<AITool>();
            foreach (var grant in row.Tools ?? [])
                tools.Add(Bind(grant, context));
            var agent = new ChatClientAgent(client, tools: tools);
            var session = await RestoreAgentSession(agent, row, context);
            result = (await agent.RunAsync(messages, session, cancellationToken: OperationTokens.Token(context))).Text;
            ValidateResult(row, result);
            if (row.History) SaveAgentSession(row, context,
                (await agent.SerializeSessionAsync(session, cancellationToken: OperationTokens.Token(context))).GetRawText());
        }
        ValidateResult(row, result);
        return result;
    }

    private string SessionBinding(WorkflowRow row) => JsonSerializer.Serialize(new
    {
        row.Model,
        row.Provider,
        row.ReasoningEffort,
        row.Temperature,
        row.MaxOutputTokens,
        row.ContextBytes,
        revision = row.Provider == null ? models.Resolve(row.Model).Resource.Revision
            : catalog.Resources.Single(r => r.Type == "provider" && r.Id == row.Provider).Revision
    });

    internal string? PriorAgentSession(WorkflowRow row, ActivityExecutionContext context)
    {
        if (!row.History) return null;
        try { return sessions.Checkpoint(context.ExecutionRunId(), row.Id, SessionBinding(row)); }
        catch (InvalidDataException error) when (error.Message == "model_profile_changed")
        {
            accounting.SetReason(context.ExecutionRunId(), error.Message);
            throw;
        }
    }

    internal async ValueTask<AgentSession> RestoreAgentSession(ChatClientAgent agent, WorkflowRow row, ActivityExecutionContext context)
    {
        var prior = PriorAgentSession(row, context);
        using var document = prior == null ? null : JsonDocument.Parse(prior);
        return document == null ? await agent.CreateSessionAsync(OperationTokens.Token(context))
            : await agent.DeserializeSessionAsync(document.RootElement, cancellationToken: OperationTokens.Token(context));
    }

    internal void SaveAgentSession(WorkflowRow row, ActivityExecutionContext context, string checkpoint)
    {
        if (!row.History) return;
        catalog.Secrets.Reject(checkpoint);
        sessions.StageCheckpoint(context.ExecutionRunId(), row.Id, SessionBinding(row), checkpoint);
    }

    internal GuardedClient OpenClient(WorkflowRow row, string run, ActivityExecutionContext context)
    {
        var db = context.GetRequiredService<IBlockState>();
        if (row.Provider != null)
        {
            var provider = row.Provider;
            var model = row.Model;
            var reasoning = row.ReasoningEffort;
            var output = row.MaxOutputTokens ?? 256;
            var size = row.ContextBytes ?? 12000;
            catalog.Secrets.Reject(provider);
            catalog.Secrets.Reject(model);
            try
            {
                if (catalog.Resources.FirstOrDefault(r => r.Type == "provider" && r.Id == provider)?.Capabilities is IWorkflowResourceValidation capabilities &&
                    capabilities.Validate(row with { Provider = provider, Model = model, ReasoningEffort = reasoning }) != null)
                    throw new InvalidDataException("invalid_model_settings");
                var client = connections.Open(provider, model, output, size, reasoning, row.Temperature, row.ProviderOptions, run, resources, accounting, revision =>
            {
                var binding = new { provider, model, revision, maxOutputTokens = output, contextBytes = size, reasoning, row.Temperature, row.ProviderOptions };
                var serialized = JsonSerializer.Serialize(binding);
                var pinned = context.GetProperty<string>("inferenceBinding");
                if (pinned != null && pinned != serialized) throw new InvalidDataException("inference_binding_changed");
                context.SetProperty("inferenceBinding", serialized);
                db.BlockEvent(run, row.Id, context.Id, "inference.bound", binding);
            });
                if (row.StreamResponse)
                {
                    if (!connections.Streaming(provider, model)) { client.Dispose(); throw new InvalidDataException("streaming_unavailable"); }
                    client.Previews = catalog.Previews;
                }
                if (row.ResponseSchema != null && connections.NativeSchema(provider, model)) client.ResponseSchema = row.ResponseSchema;
                client.CompactHistory = row.History && row.ContextBytes.HasValue;
                return client;
            }
            catch (Exception error) when (error.Message is "provider_authentication_required" or "resource_grant_denied" or "unknown_provider_connection"
                or "unsupported_provider_options" or "invalid_model_settings" or "provider_binding_changed" or "inference_binding_changed" or "provider_client_capacity")
            {
                accounting.SetReason(run, error.Message);
                throw;
            }
        }
        var alias = row.Model;
        if (row.InferenceSettings?.ContainsKey("model") == true)
        {
            var graph = catalog.DesignFor(context.GetRequiredService<IBlockState>().BlockVersion(run))!;
            if (!catalog.Models.Any(profile => profile.Id == alias && WorkflowDesign.ModelAllowed(profile, graph.Id)))
                throw new InvalidDataException("model_profile_unavailable");
            resources.DemandResource(run, "model", alias);
        }
        return models.Resolve(alias).Open(run, resources, accounting);
    }

    internal List<ChatMessage> Messages(WorkflowRow row, string prompt, string run)
    {
        if (row.Schema?.Count > 0)
            prompt +=
                "\nReturn a JSON object with these field types: "
                + JsonSerializer.Serialize(row.Schema);
        var messages = new List<ChatMessage>();
        if (row.Instructions != null) messages.Add(new(ChatRole.System, row.Instructions));
        if (row.ResponseSchema is { } contract)
            messages.Add(new(ChatRole.System, "Return a JSON value matching this schema: " + ValueSchema.Compile(contract).ProviderSchema().GetRawText()));
        foreach (var id in row.Skills ?? [])
        {
            resources.DemandResource(run, "skill", id);
            var skill = skills.Read(id);
            resources.RecordResource(run, skill.Resource);
            messages.Add(new(ChatRole.System, skill.Content));
        }
        if (row.History && row.Kind == "Managed Inference")
            foreach (var (user, text) in sessions.ChatHistory(run))
                messages.Add(new(user ? ChatRole.User : ChatRole.Assistant, text));
        messages.Add(new(ChatRole.User, prompt));
        return messages;
    }

    internal AITool Bind(string grant, ActivityExecutionContext context)
    {
        if (!toolsByGrant.TryGetValue(grant, out var tool))
            throw new InvalidDataException("Tool grant unavailable.");
        resources.DemandResource(context.ExecutionRunId(), tool.ResourceType, tool.ResourceId);
        return tool.Bind(context);
    }

    internal void ValidateResult(WorkflowRow row, string result)
    {
        catalog.Secrets.Reject(result);
        if (result.Length > 8192)
            throw new InvalidDataException("result_limit");
        if (row.Schema?.Count > 0)
        {
            using var doc = JsonDocument.Parse(result);
            foreach (var (key, type) in row.Schema)
                if (
                    !doc.RootElement.TryGetProperty(key, out var v)
                    || type switch
                    {
                        "number" => v.ValueKind != JsonValueKind.Number,
                        "boolean" => v.ValueKind
                            is not (JsonValueKind.True or JsonValueKind.False),
                        _ => v.ValueKind != JsonValueKind.String,
                    }
                )
                    throw new InvalidDataException("structured_result_mismatch");
        }

    }
}

[Elsa.Workflows.Attributes.Activity("Xin")]
public sealed class AuthoredAgent : CallableModelActivity;

[Elsa.Workflows.Attributes.Activity("Xin")]
public sealed class IntelligentDispatch : CallableModelActivity;

[Elsa.Workflows.Attributes.Activity("Xin")]
public sealed class ManagedInference : DynamicModuleActivity
{
    public override async ValueTask<(string, string)> InvokeAsync(ActivityExecutionContext context, string input) =>
        (await context.GetRequiredService<IWorkflowModel>().Invoke(Row(context), input, context), "done");
}
