using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Xin.Agent.Service;

public sealed record AgentProfile(string Id, string Model, string? Skill, string? Instructions);
public sealed class Profiles
{
    private readonly Dictionary<string, (AgentProfile Profile, Resource Resource)> entries = new();
    public Profiles(string? config, Skills skills, Catalog catalog)
    {
        if (config == null) return;
        var values = JsonSerializer.Deserialize<AgentProfile[]>(Skills.ReadFile(config, 16384), new JsonSerializerOptions(JsonSerializerDefaults.Web)
        { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow }) ?? throw new InvalidDataException("Missing profiles");
        if (values.Length > 32) throw new InvalidDataException("Too many profiles");
        foreach (var profile in values)
        {
            if (string.IsNullOrEmpty(profile.Id) || profile.Id.Length > 64 || !profile.Id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ||
                !catalog.Resources.Any(r => r.Type == "model" && r.Id == profile.Model) || profile.Instructions?.Length > 2048)
                throw new InvalidDataException("Invalid agent profile");
            if (profile.Skill != null) skills.Read(profile.Skill);
            var revision = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(profile)));
            var resource = new Resource("agent-profile", profile.Id, 1, revision, "Reusable model, instructions and skill selection");
            entries.Add(profile.Id, (profile, resource));
            catalog.AddResource(resource);
        }
    }
    public (AgentProfile Profile, Resource Resource) Resolve(string id) => entries.TryGetValue(id, out var value) ? value : throw new ApiError(422, "unknown_profile");
}
