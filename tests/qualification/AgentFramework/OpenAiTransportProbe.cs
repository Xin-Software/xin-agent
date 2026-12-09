using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI;

internal static class OpenAiTransportProbe
{
    public static async Task RunAsync()
    {
        using var handler = new FixtureHandler();
        using var transport = new HttpClient(handler);
        var sdk = new OpenAIClient(new ApiKeyCredential("offline-fixture"), new OpenAIClientOptions
        {
            Endpoint = new Uri("https://fixture.invalid/v1"),
            Transport = new HttpClientPipelineTransport(transport),
            RetryPolicy = new ClientRetryPolicy(0)
        });
        using var chat = sdk.GetChatClient("fixture-model").AsIChatClient();
        var options = new ChatOptions { MaxOutputTokens = 32, Reasoning = new() { Effort = ReasoningEffort.Low } };
        var reply = await chat.GetResponseAsync("fixture", options);
        if (reply.Usage is not { InputTokenCount: 12, OutputTokenCount: 5, CachedInputTokenCount: 2, ReasoningTokenCount: 1 })
            throw new InvalidOperationException("OpenAI usage projection changed.");
        try
        {
            await chat.GetResponseAsync("fixture", options);
            throw new InvalidOperationException("Expected the fixture's service-unavailable response.");
        }
        catch (ClientResultException ex) when (ex.Status == 503 && handler.Attempts == 2)
        {
            Console.WriteLine("OpenAI adapter sent the output cap and reasoning setting, projected usage and did not retry HTTP 503.");
        }

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        handler.WaitForCancellation = true;
        var pending = chat.GetResponseAsync("fixture", options, cancellation.Token);
        await handler.CancellationStarted.Task.WaitAsync(cancellation.Token);
        await cancellation.CancelAsync();
        try
        {
            await pending;
            throw new InvalidOperationException("Expected cancellation to interrupt the transport.");
        }
        catch (OperationCanceledException) when (handler.Attempts == 3 && handler.ObservedCancellation)
        {
            Console.WriteLine("Cancelling an in-flight request interrupted the adapter transport.");
        }
    }

    private sealed class FixtureHandler : HttpMessageHandler
    {
        internal int Attempts { get; private set; }

        internal TaskCompletionSource CancellationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool WaitForCancellation { get; set; }
        internal bool ObservedCancellation { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Attempts++;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStreamAsync(token));
            var root = body.RootElement;
            if (root.GetProperty("max_completion_tokens").GetInt32() != 32 ||
                root.GetProperty("reasoning_effort").GetString() != "low")
                throw new InvalidOperationException("Missing bounded completion or reasoning settings.");
            if (WaitForCancellation)
            {
                CancellationStarted.SetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    ObservedCancellation = true;
                    throw;
                }
            }
            if (Attempts > 1)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            const string completion = """
                {"id":"fixture","created":1,"model":"fixture-model","object":"chat.completion",
                 "choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],
                 "usage":{"prompt_tokens":12,"completion_tokens":5,"total_tokens":17,
                 "prompt_tokens_details":{"cached_tokens":2},"completion_tokens_details":{"reasoning_tokens":1}}}
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(completion, Encoding.UTF8, "application/json")
            };
        }
    }
}
