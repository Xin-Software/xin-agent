using System.Text;
using System.Text.Json;
using Xin.Agent.Core;

namespace Xin.Agent.Tools;

public abstract class GovernedTool(ProtectedValues secrets, SemaphoreSlim slot) : IRegisteredTool
{
    public abstract Resource Resource { get; }
    public abstract ToolDescriptor Descriptor { get; }
    protected virtual bool EnforceContract => false;
    protected abstract CallValue Input { get; }

    public void ValidateInput(JsonElement arguments)
    {
        var input = arguments.GetRawText();
        if (Encoding.UTF8.GetByteCount(input) > 8192) throw new InvalidDataException("tool_input_limit");
        if (EnforceContract) ValueSchema.Compile(Descriptor.InputSchema).Validate(arguments, Descriptor.Name + ".input");
        Input.Validate(input);
        RejectSecrets(arguments);
    }

    public Task<string> InvokeAsync(JsonElement arguments, string run, IToolOperations ledger, CancellationToken cancellation) =>
        Invoke(arguments, run, ledger, cancellation, EnforceContract);

    public Task<string> InvokeForWorkflowAsync(JsonElement arguments, string run, IToolOperations ledger, CancellationToken cancellation, bool typedCaller)
    {
        if (typedCaller && !EnforceContract) ValueSchema.Compile(Descriptor.InputSchema).Validate(arguments, Descriptor.Name + ".input");
        return Invoke(arguments, run, ledger, cancellation, typedCaller || EnforceContract);
    }

    public async Task<JsonElement> InvokeValueAsync(JsonElement arguments, string run, IToolOperations ledger, CancellationToken cancellation) =>
        JsonSerializer.Deserialize<JsonElement>(await InvokeForWorkflowAsync(arguments, run, ledger, cancellation, true));

    private async Task<string> Invoke(JsonElement arguments, string run, IToolOperations ledger, CancellationToken cancellation, bool typed)
    {
        ValidateInput(arguments);
        ledger.RecordResource(run, Resource);
        await slot.WaitAsync(cancellation);
        try
        {
            var call = ledger.BeginLocalCall(run, Descriptor.Name);
            try
            {
                if (Descriptor.RequiresApproval) ledger.ConsumeToolApproval(run, call, Resource, arguments);
                var result = await Dispatch(arguments, run, ledger, call, cancellation);
                if (Encoding.UTF8.GetByteCount(result) > 8192) throw new InvalidDataException("tool_result_limit");
                using var document = ReadOutput(result, typed);
                RejectSecrets(document.RootElement);
                ledger.EndLocalCall(run, call, true, new { tool = Resource.Id, Resource.Revision, result = document.RootElement });
                return result;
            }
            catch (Exception error)
            {
                var reason = error switch
                {
                    TimeoutException => "timeout",
                    OperationCanceledException => "cancelled",
                    JsonException => "invalid_json",
                    InvalidDataException or InvalidOperationException => error.Message,
                    _ => "tool_execution_failed"
                };
                ledger.EndLocalCall(run, call, false, new { tool = Resource.Id, Resource.Revision, reason });
                throw;
            }
        }
        finally { slot.Release(); }
    }

    private JsonDocument ReadOutput(string result, bool typed)
    {
        JsonDocument? document = null;
        try
        {
            document = JsonDocument.Parse(result);
            if (typed) ValueSchema.Compile(Descriptor.OutputSchema).Validate(document.RootElement, Descriptor.Name + ".output");
            return document;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            document?.Dispose();
            error.Data["xin.diagnostic"] = "tool_output";
            throw;
        }
    }

    private void RejectSecrets(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String: secrets.Reject(value.GetString()!); break;
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject()) { secrets.Reject(property.Name); RejectSecrets(property.Value); }
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray()) RejectSecrets(item);
                break;
        }
    }

    protected abstract Task<string> Dispatch(JsonElement arguments, string run, IToolOperations ledger, string call, CancellationToken cancellation);
}
