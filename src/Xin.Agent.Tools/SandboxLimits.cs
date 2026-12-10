using Microsoft.Extensions.Configuration;

namespace Xin.Agent.Tools;

public sealed record SandboxLimits(int MemoryMiB = 256, int CpuSeconds = 5, int Processes = 64, int TemporaryMiB = 4)
{
    public static SandboxLimits From(IConfiguration config)
    {
        int Limit(string key, int fallback, int min, int max) =>
            config[key] == null ? fallback : int.TryParse(config[key], out var n) && n >= min && n <= max ? n :
                throw new InvalidDataException($"{key} must be between {min} and {max}.");
        return new(Limit("Sandbox:MemoryMiB", 256, 32, 2048), Limit("Sandbox:CpuSeconds", 5, 1, 30),
            Limit("Sandbox:Processes", 64, 4, 128), Limit("Sandbox:TemporaryMiB", 4, 1, 32));
    }
}
