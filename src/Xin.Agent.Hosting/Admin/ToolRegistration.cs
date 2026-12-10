using System.Text;
using System.Text.Json;
using Xin.Agent.Core;
using Xin.Agent.Tools;

namespace Xin.Agent.Hosting;

internal sealed class ToolRegistration(string state, Catalog catalog)
{
    public object Register(JsonElement p)
    {
        Fields.Object(p, "manifest", "filename", "implementation");
        static byte[] FileBytes(JsonElement obj, string key, int maximum)
        {
            if (!obj.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String ||
                !value.TryGetBytesFromBase64(out var bytes) || bytes.Length > maximum)
                throw new ApiError(422, $"Invalid or oversized {key} file.");
            return bytes;
        }
        var manifest = FileBytes(p, "manifest", 16384);
        var filename = Fields.Text(p, "filename", 64);
        var implementation = p.TryGetProperty("implementation", out _) ? FileBytes(p, "implementation", 65536) : null;
        if (Environment.UserName == "root" || !File.Exists("/usr/bin/bwrap") || !File.Exists("/usr/bin/prlimit"))
            throw new ApiError(409, "Registered tools require Bubblewrap, prlimit and a non-root service account.");
        try
        {
            var snapshot = ToolPackage.Pin(ToolPackage.FromUpload(manifest, filename, implementation), catalog.Types);
            using var slot = new SemaphoreSlim(1);
            var tool = new ToolPackage(snapshot, catalog.Secrets, slot);
            var resource = tool.Resource;
            if (resource.Id is "read_artifact" or "store_artifact" || catalog.Resources.Any(r => r.Type == "tool" && r.Id == resource.Id && r.Revision != resource.Revision))
                throw new ApiError(409, "This tool name is in use. Choose a new name.");
            Administration.SaveTool(state, tool, snapshot, false);
            return new { resource.Id, resource.Revision, restartRequired = !catalog.Resources.Any(r => r.Type == "tool" && r.Revision == resource.Revision) };
        }
        catch (DecoderFallbackException) { throw new ApiError(422, "The manifest must be UTF-8 text."); }
        catch (InvalidDataException error) { throw new ApiError(422, error.Message); }
    }
}
