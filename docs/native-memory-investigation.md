# Native Elsa run-value investigation

The approved native-memory production cutover and current qualification are documented in [Native memory integration](native-memory-implementation.md). Earlier checkpoint findings below are historical investigation results.

Historical status at `161318d`: prototype and recommendation, not yet a production cutover. Investigated on Linux x64 with Elsa **3.11.0**, SDK **11.0.101**, runtime **11.0.1**, C# 15. At that investigated revision, production `WorkflowValues.cs` was unchanged. The subsequent approved integration has replaced it.

## Recommendation

Use native, explicitly scoped variables as the proposed authoritative working-value store, with a small Xin adapter for strict operational reads, publication and semantic metadata. The prototype demonstrates that the custom **whole-run value checkpoint is not necessary for basic typed value storage, native references, durable scopes or normal background completion**. The original recommendation was to qualify the remaining integration cases before replacement; that integration is now recorded in the linked implementation report.

Native variables remove Xin's whole-checkpoint serialization on each assignment, its parsed-snapshot cache, and the JSON-string checkpoint nested in workflow state. They do **not** provide incremental SQLite persistence. Elsa's default driver serializes all applicable variables at a commit boundary and Dapper writes the complete instance state. In the measured large-value workload that boundary is slower and allocates more than the current parsed checkpoint. This is a simplification opportunity with a workload-dependent performance benefit, not a demonstrated universal throughput improvement.

Keep the existing individual background receipt adaptation. Direct generic union outputs do **not** safely cross Elsa's object-typed bookmark queue unchanged. A JSON-text receipt decoded by the owning workflow works; it serializes one completion, not all run values. No new scheduler, value database, CLR type generation or shared background cache is required.

## Baseline and source identity

The requested comparison is `f6f3db29e0d6523d731f17403246678ae667499d`. Current development HEAD at investigation start was `a348639`; `WorkflowValues.cs` has no diff from f6f3. The later native instance-lock correction at `17fdd8b` is retained in the prototype using Elsa DistributedWorkflowClient and its local lock provider. The earlier uncached checkpoint is not used as the primary baseline.

The installed `Elsa.Workflows.Core/3.11.0` NuGet manifest records repository commit **7383ba9312889e89f39bd2d14ef688f9434d6f11**, matching the locally inspected `3.11.0` source tag. Source conclusions below refer to that commit, not current upstream documentation.

Relevant source files under that pinned [Elsa repository tree](https://github.com/elsa-workflows/elsa-core/tree/7383ba9312889e89f39bd2d14ef688f9434d6f11):

| Area | Source path |
|---|---|
| References and live blocks | `core/src/modules/Elsa.Expressions/Models/{MemoryBlock,MemoryBlockReference,MemoryRegister,ExpressionExecutionContext}.cs` |
| Typed declarations | `core/src/modules/Elsa.Workflows.Core/{Models/Input.cs,Models/Output.cs,Memory/Variable.cs}` |
| Read/write and transient output recording | `core/src/modules/Elsa.Workflows.Core/Contexts/ActivityExecutionContext.cs`; `Extensions/{InputExtensions,ExpressionExecutionContextExtensions}.cs`; `Contexts/WorkflowExecutionContext.cs` |
| Scope destruction | `core/src/modules/Elsa.Workflows.Core/Contexts/ActivityExecutionContext.Complete.cs` |
| Save/load enumeration | `core/src/modules/Elsa.Workflows.Core/Services/VariablePersistenceManager.cs` |
| Durable variable encoding | `core/src/modules/Elsa.Workflows.Core/VariableStorageDrivers/WorkflowInstanceStorageDriver.cs` |
| Type aliases | `core/src/modules/Elsa.Workflows.Core/{Services/VariableMapper.cs,Serialization/Converters/VariableConverter.cs}` |
| State extraction/restore | `core/src/modules/Elsa.Workflows.Core/Services/WorkflowStateExtractor.cs`; `Serialization/Serializers/JsonWorkflowStateSerializer.cs` |
| Commit transaction | `core/src/modules/Elsa.Workflows.Runtime/Services/DefaultCommitStateHandler.cs` |
| Physical persistence | `extensions/src/persistence/Elsa.Persistence.Dapper/Modules/Management/Stores/DapperWorkflowInstanceStore.cs` |
| Detached completion | `core/src/modules/Elsa.Workflows.Runtime/{Services/BackgroundActivityInvoker.cs,Middleware/Activities/BackgroundActivityInvokerMiddleware.cs}` |
| Completion capture and logging policy | `core/src/modules/Elsa.Workflows.Runtime/LogPersistence/Services/ActivityPropertyLogPersistenceEvaluator.cs` |
| Execution tokens | `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/{Activities/Flowchart.Tokens.cs,Models/Token.cs}` |

## Native value lifecycle

1. A `Variable<T>` is a memory-block reference, not a database row. A scope's expression execution context owns a memory register; expression contexts link to their parents. Output references can target a variable in an enclosing scope. Sibling producers therefore need an enclosing declared slot rather than assuming their local registers are shared.
2. `Output.Set` writes the referenced block and records the output in the workflow's **transient** output register. `Input<T>` can refer to that output or variable. Live reads retrieve the current object; the tested repeated reads preserve the same successful-case object identity. They do not invoke the variable driver on every read.
3. Native getters use Elsa conversion helpers. Xin must use exact operational type checks and its existing ValueSchema validation rather than treating native conversion as permission for implicit public coercion. `Input.Get` throws for absence; a presence-aware adapter uses the raw block or `GetOrDefault` with the nullable internal slot.
4. The transient output register is not a durable data store. WorkflowStateExtractor records active execution contexts, their properties, dynamic variable declarations, callbacks, bookmarks and scheduled work. It does not serialize arbitrary memory blocks or the transient output register as durable outputs.
5. VariablePersistenceManager loads declared variables into registers on recovery. It saves the variables of retained execution contexts through their storage drivers. It is not a changed-variable-only writer. A null block causes deletion; a non-null block causes a driver write.
6. WorkflowInstanceStorageDriver serializes each variable to a JsonNode in a `Variables` dictionary on its **owning execution context's properties**. The state extractor includes that dictionary. It is not a separate variable table. Direct driver reads deserialize that individual node; ordinary live variable reads do not.
7. DefaultCommitStateHandler persists bookmarks/logs, saves variables and saves the native instance in its commit transaction. DapperWorkflowInstanceStore serializes the whole WorkflowState into the `WorkflowInstances.WorkflowState` SQLite TEXT column. Public payload and graph limits are unchanged.
8. On completion, a non-root context deletes its local variables; completed execution contexts are subsequently cleared. Enclosing variables remain while their owner lives. Output values needed after a producer completes must be published to the appropriate enclosing slot. Root variables can remain in final state. Execution logs and invocation receipts have different retention from active memory.

An individual native memory assignment consequently does not visit unrelated payloads. A native **commit** still does. Neither default native variables nor the existing checkpoint promise per-value physical writes.

## Presence, union identity and native serialization

The tested internal slot is `Variable<OperationalValue<JsonElement>?>`. Its null/unassigned state means absent. Every present value has a non-null discriminated union, including `Successful<JsonElement>(null)`, zero, false and empty string. The existing converter remains authoritative for `success`, `failure` and `cancelled`; successful Failure-shaped objects remain successful. This nullable slot is internal, not a public union or nullable-success contract.

Declaration alone is not production: MemoryBlockReference can declare a block during access, and a declared native null does not record whether someone assigned null. `HasBlock` is therefore insufficient for public presence semantics. Native variable metadata's `IsInitialized` is also not proof of an application value; loading sets it before reading persisted data.

Register the closed internal type's alias in `SerializationTypeOptions` as well as the Elsa expression type catalogue. Without the serialization alias the native variable mapper warns and falls back to object. Do not permit that fallback in production projection. No user-defined schema requires a generated CLR type.

The default driver/manager also has permissive error paths: serialization failures of certain kinds log a warning and leave the stored value unchanged; load errors may log and continue. A production adapter must fail closed on an unexpected slot type, corrupt envelope or missing required value. Corrupt-state qualification remains required; native fallback must never become a successful default or trigger side-effect replay.

### Background boundary finding

The real native queue exposed a serializer incompatibility:

- Without a registered runtime union alias, the direct operational output did not survive as a usable union; the independent integer output did.
- Registering the alias adds `_type: ProbeOperationalValue` to the object-typed union envelope. Xin's converter deliberately requires exactly its three envelope properties and rejects the additional field. The actual queue stored the receipt in `BookmarkQueueDeadLetterItems` with `UnreadableOptions`.
- An actual JsonElement output receipt also failed this end-to-end prototype: the consuming input was undefined after native object-boundary conversion. A standalone serializer roundtrip alone was insufficient qualification.
- The working adapter uses an individual **string-encoded discriminated completion receipt**, then decodes it in the owning workflow and publishes `Output<OperationalValue<JsonElement>?>` to the native slot. Independent integer outputs still use native output capture. This follows the current production receipt ownership model.

The negative serializer behavior is retained as an automated test. Do not loosen the global operational converter to accept arbitrary extra fields, or claim arbitrary native generic outputs are now safe across every boundary. Background output capture also consults Elsa log-persistence policy; production receipt delivery must not accidentally depend on an author excluding output evidence. Retaining Xin's existing explicit completion receipt avoids conflating those concerns.

## Scopes, outcomes and bindings

| Requirement | Finding / proposed mapping |
|---|---|
| Activity occurrence output | Publish into a native variable owned by the smallest enclosing execution scope that contains its consumers. Use stable public port IDs mapped internally; never expose native addresses. |
| Loop-local value | Native Sequence body inside ForEach gets fresh memory and deletes locals on completion. Three iterations with process kills between them passed. Keep existing child-invocation loop isolation during a storage cutover; replacing loop orchestration is unnecessary. |
| Workflow variable | Native workflow/enclosing invocation variable, mutated only by the owning execution turn. |
| Session variable | Keep transactional Xin cross-run storage. Native invocation memory is not a substitute. |
| Parallel production | Distinct slots, joined through native token scheduling; no concurrent scalar contribution is permitted. |
| Large working value replacement | Replacing a slot releases the previous working reference when no other native input snapshot, output register or evidence retains it. Native memory is not a value-liveness analyser and offers no promise of immediate collection. |
| Selected application outcome | A per-outcome present slot can replace the broad output-alias dictionary. Native journal outcomes provide evidence, but cannot alone serve as durable binding lookup. Clear/new scope discipline is essential. |
| Operational continuation | Retain a small occurrence-scoped list of contributing source/port identities in native properties or variables. Do not store duplicate payloads there. |

Elsa's token records contain source/target **definition** IDs, outcome and consumed/blocked flags; consumed tokens are removed. They do not contain Xin's full unsuccessful-input provenance or durable output occurrence identities. A scheduling predecessor is not a list of all Join contributors. It would be incorrect to remove Xin's semantic continuation metadata merely because tokens also record outcomes. Keep only the information native memory and execution state cannot reliably reconstruct.

Replace complete successful/operational dictionary materialisation with a small resolver that looks up the referenced native slot and returns a strict operational value. Existing property access, templates, constructors, conversions, coalesce, dynamic settings and trusted arguments should call that resolver. A per-activity immutable resolved-input snapshot may reuse preflight results, but must not eagerly evaluate unavailable branches or coalesce fallbacks. Recovery bindings are evaluated only when selected. Failure-before-Cancelled and all-contribution evidence remain in FunctionalInputs, independently of native scheduling.

## Prototype and qualification

Implementation is isolated in:

- `tests/qualification/ElsaPorts/NativeMemoryProbe.cs`: native variable-backed outputs/inputs, Dapper definitions and instance persistence, token Join, ForEach, native background execution and receipt adaptation.
- `tests/qualification/ElsaPorts/memory_run.py`: four independent process lifetimes, **SIGKILL** after each durable stage, final state assertions, no dead letters, state/database bytes and RSS samples. Uses the same native instance-lock feature as current production.
- `tests/Xin.Agent.Tests/NativeMemoryInvestigationTests.cs`: native driver/state serializer cases, typed reference identity, negative object-typed receipt case and opt-in paired benchmarks.

Verified locally on x64:

- Nine ordinary cases: missing, null, zero, false, empty string, object resembling Failure, array, operational Failure, operational Cancelled; two independently typed output properties (union and integer).
- Strict WaitAll Join consumes independently persisted Failure and Cancelled values after separate branch resumes. Failure wins and both contributions remain.
- ForEach body starts with an absent local on every iteration, then writes, suspends and reads the value after restart. Exactly three fresh scopes observed.
- Single native background receipt followed by restart and typed consumption.
- Two concurrent native background branches; one returns Failure, the other safely cancels a Task.Delay with a separate cooperative token and completes normally. Each publishes only through its native receipt. Both reach strict Join, including restart between arrivals.
- Thirteen workflows complete across four process lifetimes. No native queue dead letters in the passing adapted run.

Not yet qualified for a production replacement: kill **between** background enqueue/delivery/acknowledgement, crash before operation settlement, child workflow receipt delivery with the new slots, model/tool/human integration using native slots, nested parallel loops, resource authority across the new slot mapping, outcome alias removal, corruption fail-closed behavior, public schema projection after changing module runtime outputs, and native ARM64. Existing production coverage of these areas does not qualify the prototype automatically. The module schema exporter is unchanged and its existing successful-only behavior is covered by a new descriptor-discovery test; the prototype is not a new public module API.

## Performance method and results

Raw data: [native-memory-x64.json](benchmarks/native-memory-x64.json). Hardware: Intel i5-8400, 6 cores, Fedora 45, Linux x64. Controlled Release, SDK 11.0.101/runtime 11.0.1, `DOTNET_TieredCompilation=0`, same process/hardware/configuration for paired cases. No inference, tools or client polling in the microbenchmark. Five samples of ten operations after warmup, forced collection outside the timed region. Public limits were not raised; 128/512-value probes are internal workloads.

The benchmark uses the real optimized WorkflowValues path and actual native registers, driver and state serializer. The native save/restore boundary explicitly enumerates the variables, modelling VariablePersistenceManager's all-variable behavior; it is not a timed SQL commit. Five reads reuse an existing live value; a small update replaces one slot next to unchanged large context-like message payloads. Both representations start with the same immutable payload. State sizes include native state scaffolding. Whole-value dictionary consumers are deliberately excluded, giving the checkpoint its best cached direct-read case.

Medians for 512 retained 8-KiB message payloads (about 4 MiB of logical JSON):

| Operation | Parsed checkpoint ms / allocated bytes | Native variable ms / allocated bytes |
|---|---:|---:|
| five-reads | 0.0009 / 44 | 0.0009 / 164 |
| small-update | 4.9716 / 8,518,612 | 0.0003 / 68 |
| save-boundary | 23.4219 / 8,883,242 | 37.0204 / 33,069,739 |
| restore-boundary | 20.2365 / 13,691,704 | 52.9866 / 17,774,701 |

The initial serialized native state was 4,314,881 bytes (parsed-checkpoint) versus 4,243,765 bytes (native-variable). Sizes are close: eliminating escaped checkpoint JSON is not a large compression win for these payloads.


The durable probe additionally records aggregate SQLite+WAL bytes, native state bytes, process peak RSS and wall time at each process stage. These are **native-only observations**, including startup and polling, not a paired throughput or write-amplification comparison. Managed/RSS numbers are process-wide, not isolated per-value ownership. Small differences between sub-microsecond reads are noise-sensitive. No statistical throughput claim is made.

Save frequency determines the tradeoff. Many small in-turn updates amortise the native boundary; committing after each update may favour the parsed checkpoint. Native memory does not justify weakening existing commit, intent or recovery boundaries. Future Context-sized values strengthen the reason to remove per-assignment checkpoint serialization but also expose the cost of Elsa's all-variable save. Measure actual admitted workflow commit counts before promising end-to-end gains.

## Alternatives and complexity

| Alternative | Complexity / ownership | Durability and concurrency | Assessment |
|---|---|---|---|
| Retain parsed checkpoint | Existing ~single adapter plus snapshot cache, full dictionaries, copy-on-write serialization on every update | Already qualified production owner; full state writes | Legitimate safe current choice; measured baseline, no redesign required. |
| Native variables + strict slot adapter | Removes aggregate payload checkpoint/cache; adds deterministic scope/slot projection and boundary type checks | Native driver and instance transaction; owner-only publication and existing locks | Recommended implementation direction, subject to remaining qualification; fast working updates, slower measured default save/restore. |
| Bare Output registers/references | Very little projection | Output register is transient; arbitrary local blocks not enough after restart | Rejected as durable architecture. Bind outputs to persisted variables. |
| Native MemoryStorageDriver | Simple in-process dictionary | Not durable across process loss | Rejected for durable values. |
| Obsolete WorkflowStorageDriver | Plain object property dictionary | Still whole native state, obsolete API and object-type boundary concerns | Not a forward-looking foundation; no benchmark claim. |
| Individual native properties | Can avoid one aggregate string | Requires custom type/presence/lifetime projection and object-boundary decoding | Plausible fallback but gives up much of native lexical variable lifecycle; not benchmarked as an implementation. |
| Custom incremental driver/table/cache | Additional change tracking, transaction and recovery ownership | Would require its own qualification and failure policy | Not justified by this investigation; do not add. |

## Proposed implementation and cleanup sequence

1. Review this recommendation and boundary measurements. Keep production checkpoint until the native replacement has equivalent qualification.
2. Compile stable public ports and variables to declared native slots in the existing invocation/iteration scopes. Register internal closed-type aliases. Add strict present/absent reads; fail on corrupt or unexpected representations. Keep public ValueSchema/compatibility unchanged. If module runtime outputs are wrapped, project schemas from ModuleActivity's successful generic contracts rather than exporting the internal Output wrapper.
3. Replace dictionary-based binding lookup with on-demand slot resolution, sharing only the selected activity's validated immutable inputs. Retain lazy fallback/recovery and all-input provenance. Publish values only in the owner turn.
4. Map outcomes to distinct slots and retain minimal continuation source IDs. Qualify multiple outcomes, Merge/Join, repeated occurrences, variables and every child boundary before removing old aliases.
5. Reuse existing safe background receipts, invocation receipts, resource scopes, cancellation sources and native instance locks. Do not mutate parent registers from detached jobs. Retain native fault and uncertainty distinctions. Add crash-window, human, tool and Agent qualification with the new resolver.
6. Run the full service/browser/package qualification on both architectures, add paired workflow throughput/SQLite WAL measurements and native ARM64 execution. Keep current public payload limits. Do not infer ARM64 execution from cross-publishing.
7. Remove `Checkpoint`, `Parsed`, `Writable`, whole-checkpoint `Save`, the `Xin:Values` property and complete dictionary views. Reduce WorkflowValues to a small native slot adapter (or rename it to describe that role). Remove outcome aliases only after outcome-port resolution covers their consumers. Preserve transactional sessions, semantic continuation metadata and execution evidence.

No production code, SDK/package versions outside the investigation fixture, public contracts, scheduling, Context features or Agent behavior changed in this round. No development data reset is required for this investigation.

## Reproduction and qualification record

```sh
python3 tests/qualification/ElsaPorts/memory_run.py /tmp/native-memory-durable.json
DOTNET_TieredCompilation=0 XIN_MEMORY_BENCHMARK=/tmp/native-memory-paired.json \
  dotnet test tests/Xin.Agent.Tests -c Release --no-restore \
  --filter FullyQualifiedName~NativeMemoryInvestigationTests
dotnet test tests/Xin.Agent.Tests -c Release --no-restore
python3 tests/qualification/ElsaPorts/run.py
```

The opt-in benchmark test does no measurements unless the environment variable is set.
Normal test runs therefore do not count as a benchmark execution. Raw paired samples
were collected after the existing native regression driver finished, without another
qualification workload intentionally running alongside them. This is a developer
workstation, not a dedicated benchmark host; process-wide memory and small timings
must be interpreted accordingly.

The complete existing native probe driver passed **361 assertions** across counter
and token modes (counter remains investigation coverage only). The final local .NET run passed **161 tests**, including five investigation tests
(the performance test is opt-in; the timed run is recorded separately). A native
module discovery test confirms ordinary Integer/Boolean schemas contain no
operational wrapper.
No hosted CI, browser qualification, package/installer qualification or native ARM64
execution was performed for this investigation. Those are not required to claim the
isolated native-memory observations and remain required before a production cutover.

Performance coverage limits: retained-value count and payload size, repeated reads,
small updates, all-variable save/restore boundaries, managed allocations/GC and
process memory are paired. The durable prototype covers parallel branches, repeated
iterations and hard-kill recovery, but its wall times include startup and polling.
There is no paired production throughput, long-duration Context transformation,
repeated callable-child history-growth or physical SQLite write-amplification result
in this report. Database file growth alone does not establish bytes written. These
are explicit remaining measurements, not assumed benefits of native storage.
