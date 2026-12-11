using System.Text.Json;

namespace Xin.Agent.Core;

public sealed record Submission(string Workflow, string Version, string Prompt, string Key, string? SessionId, string Fingerprint)
{
    public static Submission Parse(JsonElement data, string? key, string? fallback, IRunAdmission db, string owner, bool operatorEntry = false)
    {
        Fields.Object(data, "workflow", "workflowVersion", "input", "idempotencyKey", "sessionId");
        var sessionId = Fields.Text(data, "sessionId", 64);
        var requestedWorkflow = Fields.Text(data, "workflow", 128);
        var requestedVersion = Fields.Text(data, "workflowVersion", 128);
        string? supplied = null;
        var typed = false;
        if (data.TryGetProperty("input", out var input))
        {
            typed = input.TryGetProperty("value", out var value);
            Fields.Object(input, typed ? "value" : "prompt");
            supplied = typed ? value.GetRawText() : Fields.Text(input, "prompt", 8192);
            if (supplied?.Length > (typed ? 131072 : 8192)) throw new ApiError(422, "input_limit");
        }
        var prompt = supplied ?? "";
        db.Catalog.Secrets.Reject(prompt);
        var bodyKey = Fields.Text(data, "idempotencyKey", 128);
        if (key != null && bodyKey != null && key != bodyKey)
            throw new ApiError(422, "inconsistent_key");
        var stableKey = Fields.Key(key ?? bodyKey);
        var fingerprint = (typed ? "json-" : "") + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { requestedWorkflow, requestedVersion, prompt, sessionId })));
        if (db.Prior(owner, stableKey, fingerprint) is { } prior)
            return new(prior.Workflow, prior.WorkflowVersion, prompt, stableKey, sessionId, fingerprint);
        var session = sessionId == null ? null : db.Session(owner, sessionId);
        var workflow = requestedWorkflow ?? session?.Workflow ?? db.Default(owner) ?? fallback ?? throw new ApiError(422, "workflow_required");
        if (session != null && workflow != session.Workflow) throw new ApiError(409, "session_workflow_mismatch");
        var version = session?.WorkflowVersion ?? db.Catalog.Version(workflow);
        if (session != null && db.Catalog.Builtins.GetValueOrDefault(workflow) != version && !db.Catalog.Known(version))
            throw new ApiError(409, "workflow_version_unavailable");
        if (db.Catalog.DesignFor(version) is { } graph)
        {
            var entry = graph.Entry;
            if (graph.Data != null && graph.Callable != null && graph.Callable.Input.Type == "schema")
            {
                if (!typed) throw new ApiError(422, "typed_input_required");
                try { graph.Callable.Input.Validate(prompt); }
                catch (InvalidDataException e) { throw new ApiError(422, e.Message); }
                if (WorkflowDesign.Human(entry.Kind)) throw new ApiError(422, "typed_input_requires_data_entry");
            }
            else if (entry.Kind == "Text input" && entry.ResponseSchema is { } answer)
            {
                if (!typed) throw new ApiError(422, "typed_input_required");
                try { ValueSchema.Compile(answer).Validate(input.GetProperty("value"), "input.value"); }
                catch (InvalidDataException e) { throw new ApiError(422, e.Message); }
            }
            else if (typed) throw new ApiError(422, "unexpected_typed_input");
            else if (WorkflowDesign.Human(entry.Kind))
            {
                if (string.IsNullOrWhiteSpace(supplied)) throw new ApiError(422, "entry_answer_required");
                if (entry.Kind == "Confirmation" && !operatorEntry) throw new ApiError(403, "operator_required");
                if (entry.Kind != "Text input" && !entry.Routes.Any(r => r.Label == prompt && r.Id is not ("failed" or "operational"))) throw new ApiError(422, "invalid_choice");
            }
            else if (supplied != null) throw new ApiError(422, "entry_requires_start");
        }
        else if (typed || supplied == null) throw new ApiError(422, "prompt_required");
        if (requestedVersion != null && requestedVersion != version) throw new ApiError(422, "unknown_version");
        return new(workflow, version, prompt, stableKey, sessionId, fingerprint);
    }
}
