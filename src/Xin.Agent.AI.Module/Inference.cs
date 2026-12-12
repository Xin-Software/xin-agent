using Xin.Agent.Core;
using Xin.Agent.Workflows;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Xin.Agent.AI;

internal sealed class GuardedClient(IChatClient client, IResourceAccounting store, string run, int outputCap, int inputCap, int contextBytes, Action? release = null, float? temperature = null, string? reasoning = null, bool disableReasoningWithTools = false, Action<ChatOptions>? configure = null) : DelegatingChatClient(client)
{
    internal ExecutionPreviews? Previews { get; set; }
    internal JsonElement? ResponseSchema { get; set; }
    internal bool CompactHistory { get; set; }
    internal bool AuthoritativeContext { get; set; }

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var history = messages.ToArray();
        options = options?.Clone() ?? new ChatOptions();
        configure?.Invoke(options);
        if (AuthoritativeContext && (options.ConversationId != null || options.ContinuationToken != null || options.Instructions != null || CompactHistory))
            throw ValueSchema.Error("context", "Provider-managed history and injected instructions are unavailable for Custom activities.");
        JsonElement? providerSchema = ResponseSchema is { } schema ? ValueSchema.Compile(schema).ProviderSchema() : null;
        if (providerSchema is { } declaredResponse) options.ResponseFormat = ChatResponseFormat.ForJsonSchema(declaredResponse, "workflow_response");
        // Charge the full qualified input ceiling for every attempt, including framework function-loop calls.
        var overhead = (providerSchema is { } responseSchema ? System.Text.Encoding.UTF8.GetByteCount(responseSchema.GetRawText()) : 0) +
            System.Text.Encoding.UTF8.GetByteCount(options.Instructions ?? "") +
            (options.Tools?.OfType<AIFunctionDeclaration>().Sum(t => System.Text.Encoding.UTF8.GetByteCount(
                t.Name + t.Description + t.JsonSchema.GetRawText())) ?? 0);
        var requestBytes = overhead + JsonSerializer.SerializeToUtf8Bytes(history).Length;
        if (CompactHistory && requestBytes > contextBytes)
        {
            var original = history;
            var beforeBytes = requestBytes;
            // Retain governing messages, the initial objective and the latest user turn.
            // Evict complete intermediate user turns with their assistant calls and tool receipts.
            while (requestBytes > contextBytes)
            {
                var turns = Enumerable.Range(0, history.Length).Where(i => history[i].Role == ChatRole.User).Take(3).ToArray();
                if (turns.Length < 3) break;
                history = history[..turns[1]].Concat(history[turns[1]..turns[2]].Where(m => m.Role == ChatRole.System))
                    .Concat(history[turns[2]..]).ToArray();
                requestBytes = overhead + JsonSerializer.SerializeToUtf8Bytes(history).Length;
            }
            if (history.Length < original.Length)
                store.RecordCompaction(run, original.Length - history.Length, beforeBytes, requestBytes);
        }
        if (requestBytes > contextBytes)
        {
            store.SetReason(run, "context_limit");
            var error = new InvalidOperationException("context_limit");
            error.Data["xin.diagnostic"] = "context_limit";
            throw error;
        }
        options.MaxOutputTokens = outputCap;
        if (temperature.HasValue) options.Temperature = temperature;
        if (disableReasoningWithTools && options.Tools is { Count: > 0 } && reasoning is not (null or "none"))
        {
            store.SetReason(run, "unsupported_reasoning_with_tools");
            throw new InvalidDataException("unsupported_reasoning_with_tools");
        }
        var effort = disableReasoningWithTools && options.Tools is { Count: > 0 } ? "none" : reasoning;
        if (effort != null) options.Reasoning = new() { Effort = Enum.Parse<ReasoningEffort>(effort, true) };
        var prompt = new List<PromptPart>();
        if (options.Instructions != null) prompt.Add(new("instructions", options.Instructions));
        foreach (var message in history)
            foreach (var part in message.Contents)
            {
                switch (part)
                {
                    case TextContent text:
                        prompt.Add(new(message.Role.Value, text.Text));
                        break;
                    case FunctionCallContent call:
                        prompt.Add(new(message.Role.Value, "Tool call", JsonSerializer.SerializeToElement(new { call.CallId, call.Name, call.Arguments })));
                        break;
                    case FunctionResultContent result:
                        prompt.Add(new(message.Role.Value, "Tool result", JsonSerializer.SerializeToElement(new { result.CallId, result.Result })));
                        break;
                    default:
                        prompt.Add(new(message.Role.Value, $"[{part.GetType().Name} omitted]"));
                        break;
                }
            }
        foreach (var tool in options.Tools?.OfType<AIFunctionDeclaration>() ?? [])
            prompt.Add(new("tool definition", tool.Name, JsonSerializer.SerializeToElement(new { tool.Description, parameters = tool.JsonSchema })));
        string attempt;
        try { attempt = store.Reserve(run, inputCap, outputCap, requestBytes, prompt); }
        catch (InvalidOperationException ex)
        {
            store.SetReason(run, ex.Message is "provider_call_limit" or "input_budget_limit" or "output_budget_limit" or "usage_uncertain" ? ex.Message : "budget_exhausted");
            throw;
        }
        using var span = Observability.Source.StartActivity("provider.call");
        span?.SetTag("xin.attempt.id", attempt);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(store.Limits.ProviderSeconds));
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        ChatResponse response;
        try
        {
            if (Previews == null)
                response = await base.GetResponseAsync(history, options, deadline.Token);
            else
            {
                var updates = new List<ChatResponseUpdate>();
                var preview = new System.Text.StringBuilder();
                var bytes = 0;
                var expose = true;
                long nextPreview = 0;
                try
                {
                    await foreach (var update in base.GetStreamingResponseAsync(history, options, deadline.Token))
                    {
                        bytes += JsonSerializer.SerializeToUtf8Bytes(update.Contents).Length;
                        if (updates.Count >= 16384 || bytes > 2 * 1024 * 1024) throw new InvalidDataException("stream_response_limit");
                        updates.Add(update);
                        // Only assistant text is presentation data. Never forward reasoning or function arguments.
                        if (update.Role != null && update.Role != ChatRole.Assistant) expose = false;
                        foreach (var part in update.Contents.OfType<TextContent>()) preview.Append(part.Text);
                        if (preview.Length > 8192) throw new InvalidDataException("stream_output_limit");
                        if (expose && update.Contents.OfType<TextContent>().Any() && Environment.TickCount64 >= nextPreview)
                        {
                            var text = preview.ToString();
                            if (text.Contains("<think", StringComparison.OrdinalIgnoreCase)) expose = false;
                            if (expose) Previews.Update(run, attempt, updates.Count, text);
                            nextPreview = Environment.TickCount64 + 75;
                        }
                    }
                    response = updates.ToChatResponse();
                    if (response.FinishReason == null) throw new InvalidDataException("incomplete_stream");
                }
                finally { Previews.Clear(run, attempt); }
            }
        }
        catch (Exception ex)
        {
            var reason = ex switch
            {
                System.ClientModel.ClientResultException { Status: 401 or 403 } => "provider_access_denied",
                System.ClientModel.ClientResultException { Status: 404 } => "provider_model_unavailable",
                System.ClientModel.ClientResultException { Status: 429 } => "provider_rate_limited",
                System.ClientModel.ClientResultException { Status: 400 or 422 } => "provider_request_rejected",
                OperationCanceledException when !cancellationToken.IsCancellationRequested => "provider_timeout",
                _ => "usage_uncertain"
            };
            store.Settle(run, attempt, null, null);
            store.SetReason(run, reason);
            throw new InvalidOperationException("provider_outcome_uncertain");
        }
        if (!store.Settle(run, attempt, response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount, response.Usage?.CachedInputTokenCount, response.Usage?.ReasoningTokenCount, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, response.FinishReason?.Value))
        {
            store.SetReason(run, "usage_uncertain");
            throw new InvalidOperationException("usage_uncertain");
        }
        if (AuthoritativeContext && (response.ConversationId != null || response.ContinuationToken != null || response.AdditionalProperties is { Count: > 0 } || !ContextMessages.PortableRaw(response.RawRepresentation)))
            throw ValueSchema.Error("context", "This provider returned unsupported metadata or opaque continuation state.");
        // Optional inspection evidence is separate from the mandatory attempt and
        // conversation checkpoint. Hidden reasoning and provider internals are excluded.
        var responseParts = new List<PromptPart>();
        foreach (var message in response.Messages)
            foreach (var part in message.Contents)
                switch (part)
                {
                    case TextContent text:
                        responseParts.Add(new(message.Role.Value, text.Text));
                        break;
                    case FunctionCallContent call:
                        responseParts.Add(new(message.Role.Value, "Tool call", JsonSerializer.SerializeToElement(new { call.CallId, call.Name, call.Arguments })));
                        break;
                    case FunctionResultContent result:
                        responseParts.Add(new(message.Role.Value, "Tool result", JsonSerializer.SerializeToElement(new { result.CallId, result.Result })));
                        break;
                }
        store.RecordModelResponse(run, attempt, responseParts);
        if (response.FinishReason == ChatFinishReason.Length || response.FinishReason == ChatFinishReason.ContentFilter)
        {
            store.SetReason(run, "incomplete_completion");
            throw new InvalidOperationException("incomplete_completion");
        }
        return response;
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    // The host owns the shared underlying client.
    private Action? onRelease = release;
    protected override void Dispose(bool disposing) { if (disposing) Interlocked.Exchange(ref onRelease, null)?.Invoke(); }
}

internal sealed class FixtureClient : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var last = messages.Last();
        if (last.Text == "fixture.wait") return WaitForCancellation(cancellationToken);
        ChatMessage message;
        if (last.Role != ChatRole.Tool && options?.Tools?.OfType<AIFunctionDeclaration>().FirstOrDefault(t => t is not AIFunction) is { } callable)
        {
            var fields = callable.JsonSchema.GetProperty("properties");
            var arguments = fields.TryGetProperty("input", out var input) && input.TryGetProperty("type", out var type) &&
                type.ValueKind == JsonValueKind.String && type.ValueEquals("string")
                ? new Dictionary<string, object?> { ["input"] = last.Text }
                : JsonSerializer.Deserialize<Dictionary<string, object?>>(last.Text!)!;
            message = new(ChatRole.Assistant, [new FunctionCallContent("fixture-workflow", callable.Name, arguments)]);
        }
        else if (last.Role != ChatRole.Tool && options?.Tools?.OfType<RegisteredFunction>().FirstOrDefault(t => t.FixtureJson) is { } registered)
            message = new(ChatRole.Assistant, [new FunctionCallContent("fixture-registered", registered.Name,
                JsonSerializer.Deserialize<Dictionary<string, object?>>(last.Text!)!)]);
        else if (last.Contents.OfType<FunctionResultContent>().FirstOrDefault(t => t.CallId == "fixture-registered") is { } observed)
            message = new(ChatRole.Assistant, observed.Result?.ToString() ?? "");
        else if (options?.Tools?.Any(t => t.Name == "service_name") == true && last.Role != ChatRole.Tool)
            message = new(ChatRole.Assistant, [new FunctionCallContent("fixture-name", "service_name")]);
        else if (last.Contents.OfType<FunctionResultContent>().FirstOrDefault(t => t.CallId == "fixture-workflow") is { } receipt)
        {
            // Simulate a model selecting the logical child value for a requested
            // structured response. Text-mode fixtures retain the complete tool receipt.
            var result = receipt.Result?.ToString() ?? "";
            if ((options?.ResponseFormat is ChatResponseFormatJson || messages.Any(m => m.Role == ChatRole.System &&
                    m.Text?.StartsWith("Return a JSON value matching this schema: ", StringComparison.Ordinal) == true)) &&
                JsonSerializer.Deserialize<JsonElement>(result) is { ValueKind: JsonValueKind.Object } envelope &&
                envelope.TryGetProperty("outcome", out _) && envelope.TryGetProperty("value", out var value))
                result = value.GetRawText();
            message = new(ChatRole.Assistant, result);
        }
        else message = new(ChatRole.Assistant, last.Role == ChatRole.Tool ? "xin-agent" : "fixture: " + last.Text);
        return Task.FromResult(new ChatResponse(message)
        {
            Usage = last.Text == "fixture.missing_usage" ? null :
            new UsageDetails { InputTokenCount = 24, OutputTokenCount = 12, CachedInputTokenCount = 2, ReasoningTokenCount = 1 }
        });
    }

    private static async Task<ChatResponse> WaitForCancellation(CancellationToken ct)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        throw new InvalidOperationException("unreachable");
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public object? GetService(Type type, object? key = null) => null;
    public void Dispose() { }
}
