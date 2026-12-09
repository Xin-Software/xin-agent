using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

var invocations = 0;
var function = AIFunctionFactory.Create(() =>
{
    invocations++;
    return "approved result";
}, "approved_lookup");

using var provider = new ProbeClient();
var prompt = new ChatMessage(ChatRole.User, "Run the approved lookup.");
var raw = await provider.GetResponseAsync([prompt], new ChatOptions { Tools = [function] });
if (raw.Messages.Single().Contents.Single() is not FunctionCallContent || invocations != 0)
    throw new InvalidOperationException("Raw inference must return a proposed call without executing it.");

using var agentProvider = new ProbeClient();
var agent = new ChatClientAgent(agentProvider, tools: [function]);
var session = await agent.CreateSessionAsync();
var result = await agent.RunAsync(prompt, session);
if (result.Text != "lookup complete" || invocations != 1 || agentProvider.Attempts != 2)
    throw new InvalidOperationException("Expected one approved function and two provider attempts.");

var checkpoint = await agent.SerializeSessionAsync(session);
using var restoredProvider = new ProbeClient();
var restoredAgent = new ChatClientAgent(restoredProvider, tools: [function]);
var restoredSession = await restoredAgent.DeserializeSessionAsync(checkpoint);
var continuation = await restoredAgent.RunAsync("Continue this conversation.", restoredSession);
if (continuation.Text != "history restored" || invocations != 1 || restoredProvider.Attempts != 1)
    throw new InvalidOperationException("Restored history did not retain the paired function result.");

Console.WriteLine("Raw inference proposed one call. MAF invoked it once in two provider attempts.");
Console.WriteLine("A fresh agent restored the session and observed the prior tool-call/result pair.");

await OpenAiTransportProbe.RunAsync();

sealed class ProbeClient : IChatClient
{
    public int Attempts { get; private set; }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (++Attempts > 2)
            throw new InvalidOperationException("Exceeded qualification attempt limit.");

        var history = messages.ToList();
        var last = history.Last();
        ChatMessage reply;
        if (last.Role == ChatRole.Tool || last.Text == "Continue this conversation.")
        {
            var contents = history.SelectMany(message => message.Contents).ToList();
            if (!contents.OfType<FunctionCallContent>().Any(call => call.CallId == "lookup-1") ||
                !contents.OfType<FunctionResultContent>().Any(result => result.CallId == "lookup-1" &&
                    result.Result?.ToString()?.Contains("approved result", StringComparison.Ordinal) == true))
                throw new InvalidOperationException("Expected matching approved function call and result.");
            reply = new ChatMessage(ChatRole.Assistant,
                last.Role == ChatRole.Tool ? "lookup complete" : "history restored");
        }
        else
        {
            if (options?.Tools?.Any(tool => tool.Name == "approved_lookup") != true)
                throw new InvalidOperationException("Approved function is missing.");
            reply = new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("lookup-1", "approved_lookup")]);
        }

        return Task.FromResult(new ChatResponse(reply));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This probe qualifies non-streaming calls.");

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
