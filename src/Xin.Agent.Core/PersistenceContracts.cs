using System.Text.Json;

namespace Xin.Agent.Core;

public interface IRunAdmission
{
    Catalog Catalog { get; }
    Run? Prior(string owner, string key, string fingerprint);
    RunSession Session(string owner, string id);
    string? Default(string owner);
    Run Admit(string owner, Submission input);
    Run Get(string owner, string id);
    List<Run> List(string owner);
    Run Cancel(string owner, string id);
}

public interface ISessionStore
{
    ModelChoice? SessionModel(string run);
    bool AllowsModel(string run, string alias);
    List<(bool User, string Text)> ChatHistory(string run);
    string? Default(string owner);
    List<RunSession> Sessions(string owner);
    RunSession Session(string owner, string id);
    RunSession CreateSession(string owner, string workflow, string? modelProfile = null, string? draftVersion = null, string? workspaceId = null);
    string? Checkpoint(string run, string binding);
    void StageCheckpoint(string run, string binding, string value);
    void PinOlderSessions();
}

public interface IExecutionJournal
{
    object Inspect(string run, string section);
    void RecordActivity(string run, string activity, string occurrence, string type, double? durationMs = null);
    List<JournalEvent> Events(string owner, string id, long after, bool replay = true, string? eventType = null, string? activity = null, TraceFilter? filter = null);
    Evidence Snapshot(string run);
}

public sealed record PromptPart(string Role, string Text, System.Text.Json.JsonElement? Data = null);

public interface IResourceAccounting
{
    ExecutionLimits Limits { get; }
    void SetReason(string run, string reason);
    void RecordCompaction(string run, int omittedMessages, int beforeBytes, int afterBytes);
    Usage GetUsage(string owner, string run, bool inclusive = true);
    string Reserve(string run, int inputCap, int outputCap, int? estimatedBytes = null, IReadOnlyList<PromptPart>? prompt = null);
    bool Settle(string run, string attempt, long? input, long? output, long? cached = null, long? reasoning = null, double? elapsedMs = null, string? finish = null);
}

public interface IHumanInteractions
{
    List<Decision> Interactions(string? owner, string? id = null, string? run = null);
    Decision Respond(string? owner, string actor, string id, string response, long revision, string key);
}

public interface IWorkflowDefinitions
{
    List<WorkflowFileReference> Files();
    List<string> CallableRevisions();
    string? RevisionBody(string version);
    bool IsPublished(string id, string version);
    List<string> DraftIds();
    WorkflowDraft PublishDraft(DefinitionFile file, WorkflowDraft draft);
    void RecordDefinition(DefinitionFile file, bool published);
    JsonElement PublishedBody(string id, string version);
    List<string> HistoryVersions(string id);
    void RemoveFile(string id);
    WorkflowDraft? Draft(string id);
    void DiscardDraft(string id, long revision);
    WorkflowDraft SaveDraft(string id, long expected, string? basis, JsonElement design);
}

public interface IRunDispatch
{
    string ExecutionRunId(string instance);
    InvocationOrigin TraceParent(string run);
    TimeSpan RemainingAge(Run run);
    bool Ambiguous(string run);
    bool IsCancelling(string run);
    List<Run> Suspended();
    List<Run> LiveRecoveries();
    bool PolicyCurrent(Run run);
    void Observe(Run run, string state, string? result = null);
    (Run Run, string Prompt)? Next();
    Task WaitForWork(CancellationToken token);
    void Release(string run);
    bool HasAttempts(string run);
    bool HasExternalIntent(string run);
    bool LocalUncertain(string run);
    bool HasOpenAttempt(string run);
    string? GateActivity(Run run);
    string GateKind(Run run);
    string Response(string run);
    string CancellationOutcome(string run);
}

public interface IBlockState
{
    string BlockVersion(string run);
    void CancelVisit(string run, string visit);
    int BeginVisit(string run, string visit, WorkflowRow row);
    Dictionary<string, string> BlockValues(string run);
    void BlockEvent(string run, string block, string visit, string type, object data);
    void StageQuestion(string run, string visit, string block, string kind, string title, string description, string[] choices);
    string AssignSessionVariable(string run, string visit, string name, string value, bool add);
    string AssignTypedVariable(string run, string visit, WorkflowVariable variable, JsonElement operand, bool add);
    void PutBlockValue(string run, string key, string value);
    void VisitInput(string visit, string field, string value);
    void VisitOutput(string visit, string output);
    void SetReply(string run, string visit, string? outcome = null);
    void RouteInput(string run, string source, string target, string value, string[]? grants, bool persistValue = true);
    string QuestionAnswer(string visit);
    bool HaveQuestions(string run, IEnumerable<string> visits);
    string? ResolvedVisit(string run, IEnumerable<string> visits);
    void WaitQuestions(Run run, IEnumerable<string> visits);
}

public interface IResourceUse
{
    void DemandResource(string run, string type, string id);
    void RecordSelectionFallback(string run);
    void RecordResource(string run, Resource resource);
}

public interface IToolOperations : IResourceUse
{
    string Workspace(string run);
    string SelectedWorkspace(string run, bool write);
    ExecutionPreviews Previews { get; }
    void StageToolApproval(string run, string visit, string block, Resource tool, JsonElement arguments);
    void ConsumeToolApproval(string run, string call, Resource tool, JsonElement arguments);
    string BeginLocalCall(string run, string? toolName = null);
    void LocalIntent(string run, string call);
    void EndLocalCall(string run, string call, bool completed, object? evidence = null);
    string ReadToolArtifact(string run, string id, int offset);
    string StoreToolArtifact(string run, string call, string text);
    void ReserveWorkspaceWrite(string run, string call, string workspace, int bytes);
    string ServiceName(string run);
    (string CallId, string Result) ToolPair(string run);
    void Propose(string run, string callId);
    void ExecuteProposed(string run);
    Task<string> ApprovedServiceNameAsync(string run, CancellationToken cancellationToken);
}

// The optional local tool module supplies this capability to activity adapters.
public interface ILocalToolRunner
{
    bool Contains(string name);
    Task<string> Invoke(string prompt, string run, IToolOperations store, CancellationToken ct, string? toolName = null);
}
