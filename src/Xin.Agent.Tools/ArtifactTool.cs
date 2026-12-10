using System.Text;
using System.Text.Json;
using Xin.Agent.Core;

namespace Xin.Agent.Tools;

internal sealed class ArtifactTool : GovernedTool
{
    private readonly bool store;
    protected override CallValue Input { get; }
    public override ToolDescriptor Descriptor { get; }
    public override Resource Resource { get; }

    internal ArtifactTool(ProtectedValues secrets, bool store) : base(secrets, new SemaphoreSlim(1, 1))
    {
        this.store = store;
        static CallValue Contract(object fields) => new("object",
            JsonSerializer.SerializeToElement(fields).Deserialize<Dictionary<string, JsonElement>>());
        Input = store ? Contract(new { text = "string" }) : Contract(new { id = "string", offset = "number" });
        var output = store ? Contract(new { artifact = "string", bytes = "number" }) :
            Contract(new { id = "string", offset = "number", text = "string", characters = "number", more = "boolean" });
        var name = store ? "store_artifact" : "read_artifact";
        Descriptor = new(name, "1", "artifacts", "native", Input.ToolParameters(), JsonSerializer.SerializeToElement(output.Schema()), "native", "none", "none", 0);
        var description = store ? "Retain a text result with this execution." :
            "Read up to 512 characters of retained output from this execution, starting at a zero-based offset.";
        Resource = new("tool", name, 1, "v1", description) { Capabilities = Descriptor };
    }

    protected override Task<string> Dispatch(JsonElement arguments, string run, IToolOperations ledger, string call, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!store)
            return Task.FromResult(ledger.ReadToolArtifact(run, arguments.GetProperty("id").GetString()!, arguments.GetProperty("offset").GetInt32()));
        var text = arguments.GetProperty("text").GetString()!;
        var artifact = ledger.StoreToolArtifact(run, call, text);
        return Task.FromResult(JsonSerializer.Serialize(new { artifact, bytes = Encoding.UTF8.GetByteCount(text) }));
    }
}
