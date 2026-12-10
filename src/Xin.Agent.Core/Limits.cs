using System.Text.Json;
using System.Text.Json.Serialization;

namespace Xin.Agent.Core;

public sealed record ExecutionLimits(int Calls = 4, int CumulativeInput = 65536, int CumulativeOutput = 1024,
    int Activities = 128, int Tools = 8, int RunAgeSeconds = 3600, int ProviderSeconds = 30,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ReuseSettledReservations = false)
{
    public const int MaximumContextBytes = 64 * 1024;

    public static ExecutionLimits Load(string? file)
    {
        var limits = file == null ? new ExecutionLimits() : JsonSerializer.Deserialize<ExecutionLimits>(
            Skills.ReadFile(file, 4096), new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow }) ?? throw new InvalidDataException("Missing limits");
        return Validate(limits);
    }

    public static ExecutionLimits Validate(ExecutionLimits limits)
    {
        if (limits.Calls is < 1 or > 64 || limits.CumulativeInput is < 1 or > 1048576 ||
            limits.CumulativeOutput is < 1 or > 16384 || limits.Activities is < 1 or > 512 ||
            limits.Tools is < 1 or > 64 || limits.RunAgeSeconds is < 1 or > 86400 || limits.ProviderSeconds is < 1 or > 120)
            throw new InvalidDataException("Limits are outside supported bounds");
        return limits;
    }
}
