using System.Text.Json;

namespace Xin.Agent.Service;

public sealed record WorkflowDraft(string Id, long Revision, string? Basis, JsonElement Design);

public sealed record DefinitionFile(string Id, string Version, string Body, string Path);
