using System.Text.Json;

namespace Xin.Agent.Core;

// These are observations and operational records, never scheduling or resumability inputs.
public sealed record ActivityOccurrence(string Id, string ExecutionId, string ActivityId, string? Title,
    int Number, string Status, string? ResultCase, string? Behavior, string[] Outcomes,
    string StartedAt, string UpdatedAt, string? CompletedAt, double ObservedDurationMs,
    int Activations, OccurrenceProvenance? Provenance, BackgroundPhases Phases, EffectiveModelBinding? ModelBinding);

public enum UnsuccessfulCase { Failure, Cancelled }

public sealed record EvidenceReference(string RunId, string VisitId);
public sealed record OperationalOrigin(string? Code, string? Message, string? SourceId, EvidenceReference? Evidence);
public sealed record OriginObservation(OperationalOrigin Value);
public sealed record UnsuccessfulContribution(string Input, string Case, EvidenceReference? Evidence);
public sealed record InputContributions(UnsuccessfulContribution[] Inputs);
public sealed record RecoveryObservation(EvidenceReference? Evidence);
public sealed record RaceWinner(string Visit, string Source, string Port);
public sealed record CancellationObservation(string Source, RaceWinner? Winner = null);
public sealed record CompactionObservation(int OmittedMessages, int BeforeBytes, int AfterBytes);
public sealed record OccurrenceProvenance(OriginObservation? Origin, InputContributions? Contributions,
    RecoveryObservation? Recovery, CancellationObservation? CancellationRequest,
    CancellationObservation? CancellationSettlement, CompactionObservation? Compaction);
public sealed record PhaseObservation(string Status, string ObservedAt, double? DurationMs);
public sealed record EffectiveModelBinding(string Provider, string? Model, string Revision, int MaxOutputTokens,
    int ContextBytes, string? Reasoning, double? Temperature, JsonElement? ProviderOptions);
public sealed record BackgroundPhases(PhaseObservation? Dispatch, PhaseObservation? Background, PhaseObservation? Delivery);

public sealed record RecordPage<T>(IReadOnlyList<T> Items, string? NextCursor);
public sealed record ValueEvidence(string OccurrenceId, string PortId, string Direction, string Availability, JsonElement? Value, string? ResultCase = null, JsonElement? Contract = null);

public interface IExecutionRecords
{
    ExecutionRecordChange RecordChange(string owner, string run);
    ExecutionRecord Execution(string owner, string id);
    RecordPage<ExecutionRecord> Executions(string owner, string? after = null, int limit = 50, string? workflow = null, string? status = null);
    ValueEvidence EvidenceValue(string owner, string run, string occurrence, string direction, string port);
    RecordPage<ModelInvocationRecord> ModelInvocations(string owner, string run, string? after = null, int limit = 50);
    ModelValueEvidence ModelEvidence(string owner, string run, string attempt, string direction);
    RecordPage<ToolInvocationRecord> ToolInvocations(string owner, string run, string? after = null, int limit = 50);
    RecordPage<Invocation> ChildInvocations(string owner, string parent, string? after = null, int limit = 50);
    ToolValueEvidence ToolEvidence(string owner, string run, string invocation);
    void CheckpointObserved(string run);
    void RecordActivity(string run, string activity, string occurrence, string type, double? durationMs = null, string? ownerOccurrence = null, string? ownerActivity = null, string? phase = null, bool authored = true);
    RecordPage<ActivityOccurrence> Occurrences(string owner, string run, string? after = null, int limit = 50);
    ActivityOccurrence Occurrence(string owner, string run, string id);
}

public sealed record ModelInvocationRecord(string Id, string ExecutionId, string? OccurrenceId, string? ActivityId,
    string Status, string StartedAt, string? SettledAt, string? Provider, string? Model,
    long ReservedInput, long ReservedOutput, long? InputTokens, long? OutputTokens, long? CachedTokens,
    long? ReasoningTokens, double? DurationMs, string? FinishReason, string RequestEvidence, string ResponseEvidence);

public sealed record ToolInvocationRecord(string Id, string ExecutionId, string? OccurrenceId, string? Tool,
    string Status, string StartedAt, string? SettledAt, bool Dispatched, bool Settled, bool Uncertain,
    bool Approved, string ResultEvidence, string Kind = "registered", string? ChildExecutionId = null, string? ModelCallId = null, string? ModelInvocationId = null);

// Latest observed successful native commit only. It is NOT a watermark for the current
// record revision, observed occurrences, or settled/consumed operational receipts.
public sealed record ExecutionRecord(string Id, string WorkflowId, string WorkflowRevision, string Status,
    string AdmittedAt, string UpdatedAt, string? NativeCheckpointObservedAt, string? ParentExecutionId,
    string? ParentOccurrenceId, string? ApplicationOutcome, JsonElement? Value, string? Reason, Usage Usage, string? ResultCase, JsonElement? Failure, JsonElement? Cancellation);

public sealed record ExecutionRecordChange(string ExecutionId, long Revision, string Status);

public sealed record ModelValueEvidence(string InvocationId, string Direction, string Availability, JsonElement? Value);

public sealed record ToolValueEvidence(string InvocationId, string Availability, JsonElement? Value);
