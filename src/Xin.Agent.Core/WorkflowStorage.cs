using System.Text.Json;

namespace Xin.Agent.Core;

public sealed record WorkflowDraft(string Id, long Revision, string? Basis, JsonElement Design);

public sealed record WorkflowFileReference(string Id, string Version, string Path);

public sealed record DefinitionFile(string Id, string Version, string Body, string Path);
