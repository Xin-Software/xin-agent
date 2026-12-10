using System.Text.Json;

namespace Xin.Agent.Core;

public sealed record ToolDescriptor(string Name, string Version, string Category, string Implementation,
    JsonElement InputSchema, JsonElement OutputSchema, string Protocol, string Workspace, string Network, int TimeoutSeconds, bool RequiresApproval = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int ContractVersion = 0)
{
    internal bool Exposes(string path)
    {
        var schema = OutputSchema;
        foreach (var part in path.Split('.'))
            if (!schema.TryGetProperty("properties", out var properties) || !properties.TryGetProperty(part, out schema))
                return false;
        return true;
    }
}

public sealed record PinnedToolContract(string Binding, string Revision, JsonElement Input, JsonElement Output);

public interface IRegisteredTool
{
    string Binding => Resource.Type == "command" ? "command:" + Resource.Id : Resource.Id;
    Resource Resource { get; }
    ToolDescriptor Descriptor { get; }
    void ValidateInput(JsonElement arguments);
    Task<string> InvokeAsync(JsonElement arguments, string run, IToolOperations ledger, CancellationToken cancellation);

    async Task<string> InvokeForWorkflowAsync(JsonElement arguments, string run, IToolOperations ledger, CancellationToken cancellation, bool typedCaller)
    {
        if (typedCaller || Descriptor.ContractVersion == 2)
            return (await InvokeValueAsync(arguments, run, ledger, cancellation)).GetRawText();
        return await InvokeAsync(arguments, run, ledger, cancellation);
    }

    async Task<JsonElement> InvokeValueAsync(JsonElement arguments, string run, IToolOperations ledger, CancellationToken cancellation)
    {
        ValueSchema.Compile(Descriptor.InputSchema).Validate(arguments, Descriptor.Name + ".input");
        var result = JsonSerializer.Deserialize<JsonElement>(await InvokeAsync(arguments, run, ledger, cancellation));
        ValueSchema.Compile(Descriptor.OutputSchema).Validate(result, Descriptor.Name + ".output");
        return result;
    }
}

// Adapter for compiled capabilities whose dispatcher already owns accounting and intents.
public sealed class NativeTool : IRegisteredTool
{
    private readonly CallValue input;
    private readonly CallValue output;
    private readonly Func<JsonElement, string, IToolOperations, CancellationToken, Task<string>> invoke;
    public Resource Resource { get; }
    public ToolDescriptor Descriptor { get; }

    public NativeTool(Resource resource, CallValue input, CallValue output, string workspace, string network,
        Func<JsonElement, string, IToolOperations, CancellationToken, Task<string>> invoke)
    {
        this.input = input;
        this.output = output;
        this.invoke = invoke;
        Descriptor = new(resource.Id, resource.Revision, resource.Type == "command" ? "process" : "general",
            "native", input.ToolParameters(), JsonSerializer.SerializeToElement(output.Schema()), "native", workspace, network, 0, ContractVersion: input.Type == "schema" || output.Type == "schema" ? 2 : 0);
        Resource = resource with { Capabilities = Descriptor };
    }

    public void ValidateInput(JsonElement arguments) => input.Validate(input.ToolInput(arguments));

    public async Task<string> InvokeAsync(JsonElement arguments, string run, IToolOperations ledger, CancellationToken cancellation)
    {
        ValidateInput(arguments);
        ledger.DemandResource(run, Resource.Type, Resource.Id);
        var result = await invoke(arguments, run, ledger, cancellation);
        output.Validate(result);
        return output.Type == "string" ? JsonSerializer.Serialize(result) : result;
    }
}
