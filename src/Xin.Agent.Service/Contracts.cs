using System.Text.Json;

namespace Xin.Agent.Service;

public class ApiError(int status, string code) : Exception(code)
{
    public int Status { get; } = status;
}

public sealed record Run(string RunId, string Workflow, string WorkflowVersion, string State, string CreatedAt, string? Result, string? SessionId)
{
    public string? Reason { get; init; }
}
public sealed record Decision(string InteractionId, string RunId, long Revision, string State, string? Response, string ExpiresAt, string Kind, string Description, string CreatedAt)
{
    [System.Text.Json.Serialization.JsonIgnore] public string? Question { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string[]? Choices { get; init; }
    public string Title => Question ?? Kind switch { "confirm" => "Confirm request", "live-agent" => "Approve service_name tool", "choice" => "Select a mode", "structured" => "Provide an answer", _ => "Enter a response" };
    public string Authority => Kind is "confirm" or "live-agent" ? "operator" : "owner";
    public string? Operation => Kind == "live-agent" ? "service_name:{}" : null;
    public string[] Options => Choices ?? Kind switch { "confirm" or "live-agent" => ["approve", "reject"], "choice" => ["draft", "review"], _ => [] };
}
public sealed record JournalEvent(string EventId, string RunId, long Sequence, string OccurredAt, string Type, string? ActivityId, string? OccurrenceId, JsonElement Payload)
{
    public int SchemaVersion => 1;
    public string TraceId => RunId;
    public string Durability => "durable";
}

public sealed record Submission(string Workflow, string Version, string Prompt, string Key, string? SessionId, string Fingerprint)
{
    public static Submission Parse(JsonElement data, string? key, string? fallback, RunStore db, string owner, bool operatorEntry = false)
    {
        Fields.Object(data, "workflow", "workflowVersion", "input", "idempotencyKey", "sessionId");
        var sessionId = Fields.Text(data, "sessionId", 64);
        var requestedWorkflow = Fields.Text(data, "workflow", 128);
        var requestedVersion = Fields.Text(data, "workflowVersion", 128);
        string? supplied = null;
        if (data.TryGetProperty("input", out var input)) { Fields.Object(input, "prompt"); supplied = Fields.Text(input, "prompt", 8192); }
        var prompt = supplied ?? "";
        ProtectedValues.Reject(prompt);
        var bodyKey = Fields.Text(data, "idempotencyKey", 128);
        if (key != null && bodyKey != null && key != bodyKey)
            throw new ApiError(422, "inconsistent_key");
        var stableKey = Fields.Key(key ?? bodyKey);
        var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { requestedWorkflow, requestedVersion, prompt, sessionId })));
        if (db.Prior(owner, stableKey, fingerprint) is { } prior)
            return new(prior.Workflow, prior.WorkflowVersion, prompt, stableKey, sessionId, fingerprint);
        var session = sessionId == null ? null : db.Session(owner, sessionId);
        var workflow = requestedWorkflow ?? session?.Workflow ?? db.Default(owner) ?? fallback ?? throw new ApiError(422, "workflow_required");
        if (session != null && workflow != session.Workflow) throw new ApiError(409, "session_workflow_mismatch");
        var version = session?.WorkflowVersion ?? Catalog.Version(workflow);
        if (WorkflowLibrary.DesignFor(version) is { } graph)
        {
            var entry = graph.Entry;
            if (WorkflowDesign.Human(entry.Kind))
            {
                if (string.IsNullOrWhiteSpace(supplied)) throw new ApiError(422, "entry_answer_required");
                if (entry.Kind == "Confirmation" && owner != "local-operator" && !operatorEntry) throw new ApiError(403, "operator_required");
                if (entry.Kind != "Text input" && !entry.Routes.Any(r => r.Label == prompt && r.Id != "failed")) throw new ApiError(422, "invalid_choice");
            }
            else if (supplied != null) throw new ApiError(422, "entry_requires_start");
        }
        else if (supplied == null) throw new ApiError(422, "prompt_required");
        if (requestedVersion != null && requestedVersion != version) throw new ApiError(422, "unknown_version");
        return new(workflow, version, prompt, stableKey, sessionId, fingerprint);
    }
}

public static class Fields
{
    public static void Object(JsonElement data, params string[] allowed)
    {
        if (data.ValueKind != JsonValueKind.Object)
            throw new ApiError(422, "expected_object");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in data.EnumerateObject())
            if (!allowed.Contains(field.Name) || !seen.Add(field.Name))
                throw new ApiError(422, "unexpected_field");
    }

    public static string Key(string? key) => key is { Length: > 0 and <= 128 } && key.All(c => c is >= '!' and <= '~')
        ? key : throw new ApiError(422, "invalid_idempotency_key");

    public static string? Text(JsonElement data, string name, int max)
    {
        if (!data.TryGetProperty(name, out var field)) return null;
        if (field.ValueKind != JsonValueKind.String || field.GetString() is not { } value || value.Length > max)
            throw new ApiError(422, "invalid_" + name);
        return value;
    }

    public static long Number(JsonElement data, string name, long fallback)
    {
        if (!data.TryGetProperty(name, out var field)) return fallback;
        if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt64(out var value) || value < 0) throw new ApiError(422, "invalid_" + name);
        return value;
    }
}

public sealed record ModelChoice(string Id, string Provider, string Model, string Revision, string[] Workflows);

public static class Catalog
{
    public static List<ModelChoice> Models { get; } = [];
    public static HashSet<string> SelectableModelWorkflows { get; } = ["agent", "workspace-agent"];
    public static IEnumerable<ModelChoice> Choices(string workflow, string? version = null) => WorkflowLibrary.DesignFor(version ?? Active.GetValueOrDefault(workflow)) is { } graph
        ? Models.Where(m => graph.Rows.Any(r => r.Kind is "Inference" or "Agent" && r.Model == "session.model") && WorkflowDesign.ModelAllowed(m, workflow)) : SelectableModelWorkflows.Contains(workflow) || WorkflowLibrary.LegacySessionModels.ContainsKey(version ?? Active.GetValueOrDefault(workflow) ?? "")
        ? Models.Where(p => p.Workflows.Contains(workflow)) : [];
    private static readonly List<Resource> resources = [];
    public static string PolicyRevision { get; private set; } = "";
    public static void SealPolicy(IEnumerable<Resource> skills, string? endpoint, ExecutionLimits limits)
    {
        var inputs = resources.Concat(skills).OrderBy(r => r.Type).ThenBy(r => r.Id).Select(r => new { r.Type, r.Id, r.Revision });
        PolicyRevision = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { inputs, endpoint, limits })));
    }

    public static IEnumerable<Resource> Resources => resources;
    public static void AddResource(Resource resource) => resources.Add(resource);
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Active = new();
    internal static IReadOnlyDictionary<string, string> Builtins => definitions;
    internal static bool ShowExamples { get; set; } = true;
    internal static bool Supports(string name) => definitions.ContainsKey(name);
    public static IReadOnlyCollection<string> Names => Active.Keys.Concat(ShowExamples ? definitions.Keys : []).Distinct().Order().ToArray();
    private static readonly Dictionary<string, string> definitions = new() { ["echo"] = "xin-echo-v1", ["confirm"] = "xin-confirm-v1" };
    public static string? Gate(string workflow) => workflow switch { "confirm" => "confirmation", "choice" or "text" or "structured" or "wait-event" or "delegate" => workflow, _ => null };
    public static void Register(string name, string version) => definitions.Add(name, version);
    public static string Version(string name) => Active.TryGetValue(name, out var managed) ? managed : ShowExamples && definitions.TryGetValue(name, out var version) ? version : throw new ApiError(422, "unknown_workflow");
}
