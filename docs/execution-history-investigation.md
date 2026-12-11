# Execution history ownership investigation

Status: historical investigation. Its proposed native-history ownership is superseded by [first-class Xin execution records](execution-records-implementation.md). Source findings and measurements remain relevant. Native memory is the accepted production architecture. This round does not rename the product, expose native Elsa endpoints, change Agent inference, or introduce another event store.

## Baseline and scope

`8038cd6` was already fast-forwarded into `dev`; no divergent experimental changes remained. Stage 1 adds preservation assertions for six corrupted-state restorations and a real save-time serialization fault, and removes the unused string session-assignment adapter and final aggregate `BlockValues` reader. The integrated production comparison baseline is `0c811eb` (production cleanup `5c460f2`, integrity qualification `5e46777`, and the frozen-fixture dependency cleanup). The history prototype changes only qualification fixtures.

The native variable driver, fail-closed manager, invocation memory, on-demand bindings, turn commits, completion receipts, instance locking and transactional session state remain unchanged. `Xin:Values` has no production reader/writer: its remaining checks reject incompatible development state. Frozen checkpoint benchmarks remain test-only. See [native memory implementation](native-memory-implementation.md) for explicit development reset instructions and the historical performance investigation. Do not delete or migrate old state automatically.

## Recommendation

Use Elsa's activity execution store and workflow execution log as the authoritative ordinary lifecycle history. Add a small, allowlisted semantic/evidence projection at the activity boundary. Keep admission, authority, budgets, intents, receipts, approvals, session mutation and uncertain-operation state in Xin's transactional stores. Publish a read-only inspection API over those owners, not a materialized merged history database.

**Do not remove `ActivityEvidence`, `block_visits`, `journal` or `payloads` yet.** They currently contain correctness dependencies as well as observation. Enabling native logging is not sufficient: dynamically produced native-slot values do not automatically become native `Output<T>` history. The shadow prototype confirms this. Broad migration needs the ownership changes below reviewed first.

## Current information inventory

Paths below are under `src/` unless otherwise stated. "Retain" means retain through the applicable recovery/idempotency lifetime, not unlimited retention. Observational payloads should have separately configurable retention after their correctness dependencies have been extracted.

| Category / storage | Producer and recording boundary | Consumers / correctness | Duplication, sensitivity, proposed owner and retention |
|---|---|---|---|
| `runs`, `admissions`, `dispatching`, pinned workflow/resource/policy records | `RunStore`, admission and dispatch transactions | ownership, idempotency, run queue, recovery, session completion, public list/status | Some native lifecycle duplication, but queued admission and uncertainty are Xin business state. Retain Xin admission/terminal receipt; derive native execution status rather than replacing admission with a native status enum. Inputs/results may be sensitive. |
| `journal`, `payloads`: `activity.*` | `Elsa/Observability.cs` (`ActivityEvidence`), before/after each native pipeline visit | trace, metrics, notifications; **`RecordActivity` counts `activity.started` to enforce tree-wide activity limit** | Native lifecycle/timing duplicates. Move activity admission accounting out before removal. Native elapsed lifecycle is not necessarily the middleware's substantive-operation duration. |
| `journal`: `block.started`, `block.routed`, `operation.*`, `inference.bound` | `WorkflowBlock`, `WorkflowOperations`, `WorkflowModel` | browser trace, recovery visibility, operational provenance, selected application outcome | Observational semantic metadata can move to native journal. Failure contributions and outcome IDs need explicit projection; native Completed alone is misleading. Redact safe messages and bindings. |
| `block_visits`, `visit_inputs` | `WorkflowStorage.BeginVisit/VisitInput/VisitOutput`; normal output and operational envelopes | execution/blocks, model-call title/ordinal joins; **`AssignTypedVariable` uses visit output as transactional mutation receipt** | Ordinary payload history can move to Elsa, but the mutation receipt cannot become optional history. Input/operand/output can contain sensitive data. Keep session receipt until session/recovery retention permits deletion. |
| `block_values` | admission fields, terminal outcome/visit, transactional session updates | native binding admission overlay, exactly-one-terminal enforcement, session commit | Not the removed native working-value store. Retain business fields and receipt identity; no wholesale table deletion. |
| `session_variables`, `session_versions`, `session_updates`, session Agent checkpoints | sessions + variable mutation + successful turn commit | cross-run state, model history, revision binding, idempotent updates | Xin authoritative, not observation. Actual model conversation/tool results may be sensitive. Keep according to session lifecycle. |
| `local_calls`, `local_intents`, `tool_approvals`, workspace quota | `LocalTools`, `ToolApprovals`, before dispatch/side effect and settlement | admission, permission, approval, uncertainty, resource accounting | Xin authoritative. **Tool limits currently count journal `tool.started`**, even though most calls have receipts. `ServiceName` has no local-call receipt; callable-as-tool admission uses invocation records. Existing fields do not yet provide one complete budget count. |
| `attempts`, `usage_detail` | `Usage.Reserve/Settle` transactional reservation/settlement | inference limits, uncertain usage, token accounting, usage queries | Already Xin authoritative; do not copy into Elsa accounting. Add presentation by joining attempt IDs. Duration/finish currently also live in journal payloads, not all in attempts. |
| `model_prompts` | same reserve transaction, redacted prompt parts with attempt/visit | prompt inspection; **open-attempt concurrency uses its visit association** | Payload is observational but correlation is operational. Separate mandatory attempt occurrence/model identity from optional prompt capture before disabling it. Ordinary activity history is insufficient for multiple Agent requests. |
| model responses/tool calls/results | Agent session checkpoint, activity output, tool evidence and invocation receipts | model continuation/tool-call IDs, inspection, cross-turn history | Complete per-request response messages are not uniformly stored as independent records. Do not claim lifecycle history reconstructs the actual conversation. Keep required Agent/receipt data; future optional native event payload may record a redacted response linked to attempt. |
| `invocations`, `run_tree` | `WorkflowInvocations`: admission, delivery/consumption, child settlement | pinned child contract, bound arguments, authority, model call ID, exactly-once logical delivery, loop/race settlement | Xin authoritative operational receipts. Native scheduling-chain fields do not replace Xin's manually admitted child topology. Retain through parent/child recovery; arguments/results sensitive. |
| `block_questions`, external decisions/checkpoints | stage before exposing question, resolve with ownership/revision/idempotency transaction | approval, expiry/cancel, stale response rejection, bookmark admission, transcript | Xin business state, not a native log. Native bookmark is execution readiness, not approval authority. Question/answer sensitive; retain resolution receipt independently of display payload. |
| background individual completion receipt and operation state | native background context properties, delivery/resumption | mandatory union decoding, occurrence ownership, cancellation/uncertainty, no redispatch | Native durable completion mechanism + Xin semantics. **Never governed by optional evidence switches.** Do not count detached execution and owner resumption as separate substantive calls. |
| `external`, `inbox`, `callbacks`, `external_decisions`, remote checkpoints/cancellations | external dispatch, callback admission, status/response/cancel transactions | digest/idempotency, external ownership, uncertainty/recovery | Xin authoritative, often sensitive. Native history cannot replace these receipts. |
| `resource_scopes`, resolutions, policies, workspace usage | selection/admission and path governance | grants, operator revision, quotas, recovery authority | Xin authoritative. Data/evidence references confer no authority. Native metadata can hold safe IDs for display only. |
| `tool_artifacts` | tool execution, quota-controlled insert | paged tool/inspection access | Xin optional large payload store linked to mandatory call; currently 24-hour expiry, per-call/root/global quotas. Expiry must not delete call intent/settlement. |
| annotations, metrics, reasons | explicit public operations; sequence coupled to journal | inspection and user notes | Not native execution facts. Could remain small Xin user-owned records with independent IDs; do not duplicate into lifecycle log solely for ordering. Secret rejection applies. |
| native instance/bookmarks | Elsa turn commit | execution recovery and active state | Authoritative runtime state, not history deletion target while recoverable. Working variables may be released at scope completion. |
| native activity records and execution log | native capture + commit sinks | current native tools; proposed public history | Lifecycle duplicated today. Record inputs/outputs/properties/journal are configurable; faults and metadata need separate filtering. |
| process logs, tracing, metrics, previews | ILogger, ActivitySource/Meter, `ExecutionPreviews` | operations, transient model streaming | Diagnostic/transient; not durable proof. Preview has no replay guarantee. Never substitute for receipts. |

Significant API consumers: `Hosting/Protocol.cs`, `Replay.cs`, REST routes in `HostApplication.cs`, `Sqlite/Evidence.cs`, `Metrics.cs`, `Sessions.Transcript`, `Usage.ModelCalls/ModelPrompt`; Go `clients/web/internal/protocol/{events,client}.go` and execution inspector handlers. Current websocket/SSE replay polls the journal, not native notifications. Replay window is 128 events, page size 64; trace reads the retained journal. The window is not a database retention policy.

## Correctness dependencies to extract first

1. `Sqlite/Observability.RecordActivity` and `WorkflowInvocations.TreeEvents` enforce activity budget using journal records across the invocation tree. Preserve the exact intended activation/resumption charging policy explicitly; an occurrence count alone may change charges. Use an atomic admission ledger/counter, not optional history.
2. `LocalTools.BeginLocalCall`, `ToolEvidence.ServiceName` and `WorkflowInvocations.Admit` enforce the same tool budget through `tool.started`. Reuse local-call and invocation admissions, but first cover ServiceName and distinguish callable-tool versus deterministic child admission. Do not double-charge children or count only successful tools. A single atomic root-budget update is preferable to three observational queries.
3. `WorkflowBlock.AssignTypedVariable` reads and writes `block_visits.output` with the variable mutation. Replace with a small explicit mutation receipt keyed by run/occurrence, containing its resulting typed value, in the **same SQLite transaction**. Native history is committed on another boundary and may be excluded/deleted.
4. `Usage.Reserve` uses `model_prompts.visit` to distinguish concurrently active attempts. Move mandatory occurrence correlation to attempts before prompt recording becomes optional. Preserve reservations and conservative uncertain-settlement rules.
5. `Evidence.Snapshot.ToolFailures`, `Sessions.Transcript`, model-call titles, annotations and metrics sequence links need new read projections/identities. These are presentation dependencies, not a reason to keep the entire journal indefinitely.
6. `ActivityEvidence` also installs `Catalog.CurrentBlock`, marks native background owner resumption, and emits telemetry. Deleting its logging calls is not equivalent to deleting the middleware. Retain a small execution-context/authority correlation component.

No correctness record is removed in Stage 2. Disabling all Xin evidence today is **not qualified safe**, because the above dependencies remain.

## Installed Elsa 3.11.0 findings

Source checked at tag `3.11.0`, commit `7383ba9312889e89f39bd2d14ef688f9434d6f11`. Source paths below are relative to [elsa-core at that revision](https://github.com/elsa-workflows/elsa-core/tree/7383ba9312889e89f39bd2d14ef688f9434d6f11). Official [log-persistence documentation](https://docs.elsaworkflows.io/optimize/log-persistence) describes capture scopes; [persistence documentation](https://docs.elsaworkflows.io/guides/persistence) describes stores and retention. Installed source takes precedence over version-mixed documentation.

* `core/src/modules/Elsa.Workflows.Runtime/Services/DefaultCommitStateHandler.cs`: bookmarks, dirty activity records, workflow execution log, variables and instance are persisted through native commit. The installed Dapper feature does not replace `IWorkflowCommitTransaction`: the default `NoopWorkflowCommitTransaction` provides no cross-store atomic transaction. History may be written before a later variable or instance failure. Dirty state/log buffers clear after successful commit sequence; commit-buffer notifications flush afterwards, then `WorkflowStateCommitted` fires. This is not a per-activity durable event stream.
* `Services/StoreActivityExecutionLogSink.cs`: maps dirty contexts and upserts records by context ID. `Extensions/ActivityExecutionContextRecordExtensions.cs` captures a snapshot before later context mutation; a late outer middleware change may miss it. Project semantic metadata **before completion/capture**, not after `await next` by assumption.
* `Services/DefaultActivityExecutionMapper.cs`: maps native evaluated inputs, output register, context properties, journal data, metadata, exception, start/completion and scheduler identities. `ActivityState` is native evaluated input state, not automatically Xin's logical binding inputs. Direct memory-slot assignments do not populate the output register. Generic `ModuleActivity<TInput,TResult>` does explicitly set its native `Result` output, so capture differs between module results and dynamic builtin slots; one global capture assumption is invalid. The mapper creates serialized snapshots, but the Dapper activity store maps and serializes the public record fields again rather than using that snapshot; native history also has serialization costs. No optimization of that mechanism is attempted in this round.
* `ActivityExecutionRecord.Id` is occurrence identity; ActivityId is definition identity. Status, bookmarks and start/completion describe native lifecycle. Duration includes suspension when calculated from those timestamps; it is not inference CPU/transport duration. Persisted records can update from suspended to completed.
* `WorkflowExecutionLogRecordExtractor` creates log IDs and preserves native workflow sequence and occurrence IDs. `ActivityExecutionContext.AddExecutionLogEntry` adds ordered in-memory events. `ExecutionLogMiddleware` records Started/Resumed/Suspended/Faulted; completion/outcomes are recorded by native completion paths. Native fault payload includes exception message, data and stack, not necessarily safe for public display. `Extensions/LogExtensions.SanitizeLogMessage` only replaces NUL characters; it is not credential or content redaction.
* `LogPersistence/Services/ActivityPropertyLogPersistenceEvaluator.cs` and mapper: input/output/internal-state controls are distinct. `JournalData` is filtered with **InternalState**, alongside all context properties. Enabling it broadly also captures configured rows/receipts/other implementation properties. `Metadata` is copied separately. `AddExecutionLogEntry` payload is not suppressed by input/output Exclude. Therefore neither API is an automatic secret-redaction boundary.
* `IActivityExecutionStore`, `IWorkflowExecutionLogStore`, `IWorkflowInstanceStore` provide native read boundaries. Dapper activity store offers ID/instance filters, counts and summary queries; do not blindly expose its unbounded FindMany methods. Native log store has paging support. A bounded repository adapter is preferable to materializing all occurrences in an API response.
* `Services/WorkflowCommitNotificationBuffer.cs` and commit handler distinguish live notifications from committed-store notifications. Activity activation can occur before any persisted activity record exists. `ActivityExecuted` also fires on the exception path before fault handling, while status may still be Running; use `ActivityFaulted` and terminal lifecycle notifications rather than treating Executed as Completed. Commit notifications are useful refresh signals, not durable subscriber queues; subscriber failure after commit cannot roll the commit back.
* `BackgroundActivityInvoker`/middleware capture outputs subject to log mode, journal and context properties through the background boundary. The production explicit string completion receipt stays mandatory and independent. Source shows journal capture but does not prove every semantic payload survives object-typed background serialization; qualify its approved schema separately.
* `extensions/src/retention/Elsa.Retention` includes instance filters, related-entity collectors and deletion strategies for activity history, workflow logs and bookmarks. Native workflow-instance deletion handlers delete related logs. No native retention feature is currently configured in Xin. Enabling default deletion is not a product retention policy: admitted/suspended/uncertain invocations and required child execution state must remain protected.

## Proposed public inspection boundary

Keep stable opaque execution and occurrence IDs, workflow revision and public activity ID. Native occurrence IDs can be reused as opaque IDs; do not expose CLR type names, native properties, memory addresses or Elsa database columns.

Proposed query concepts (REST and JSON-RPC expose the same service):

* Executions: owner-authorized, bounded cursor listing by workflow/session/status/time; distinguish admission status, runtime lifecycle, and operational terminal result.
* Execution detail: pinned contract, terminal application outcome/value or operational Failure/Cancelled, active interactions, unresolved/uncertain operations and child links.
* Occurrences: bounded ordered pages with activity/occurrence IDs, parent/scheduling correlation where meaningful, native lifecycle, semantic mode (`executing`, `produced-failure`, `propagated-failure`, `recovering`, `propagated-cancelled`), selected application outcome, timing and evidence availability.
* Evidence: explicit input/output port identity, successful contract, presence, operational case, redacted value or unavailable/expired marker. A successful Failure-shaped object stays success. Do not infer union cases from object shape.
* Operations: model attempts, tool admissions, child invocations and interactions queried by their existing durable IDs. Usage projects reservations/settlements, not inferred log counts. Parent visibility never automatically grants child payload access.
* History: bounded native event pages with optional semantic events; native event identity/sequence is scoped to an execution. Do not pretend there is one transactional order across Elsa and Xin SQLite stores. A combined view uses opaque multi-source cursors/high-water marks and reports its consistency boundary.

A small read-only projection layer performs authority checks **before** native lookup, then maps allowlisted fields. No duplicated history tables or requirement for consumers to understand the source. Return explicit unavailable/retained-until/completeness fields; absence of evidence is not absence of execution. Avoid a misleading single `asOfSequence` spanning separate stores.

Live notifications: project native activation/completion signals as provisional events, with occurrence/attempt identity; use `WorkflowStateCommitted` and native history-update signals to advertise a durable history watermark. Persisted native history is not itself proof of a successful instance checkpoint: with Dapper, earlier history writes can survive a later save failure. Expose `checkpointConfirmed` only where authoritative instance/receipt reconciliation establishes it; otherwise report unknown, not true. Emit Xin operation/approval changes only after their own transaction commits. Reconnection fetches bounded durable history and current operational state; missed provisional previews are not replayable. Declare that distinction in the protocol. No second durable notification log is needed unless product requirements demand replay of precommit observations (not proposed).

## Semantic payload and security policy

Use a versioned small allowlist: operational case, produced/propagated/recovered mode, original evidence identity, all unsuccessful contribution source IDs, selected public outcome/port IDs, cancellation source/winner identities, safe model binding IDs. Keep authority and receipts outside optional metadata. Separate optional value evidence from semantic status: a history page must not call a propagated Failure a successful substantive operation merely because Elsa reports Completed.

Prefer a narrow native mapper/capture adapter that projects already validated/redacted public values and approved journal keys while excluding context properties. Do not switch global InternalState to Include in production to obtain one journal field. Do not serialize the entire configured row. Reuse `Catalog.Secrets` before durable payload capture and enforce size/retention limits; known-secret substitution alone does not identify sensitive user documents. Schema/resource evidence policy must also allow excluding content. Never surface raw Exception/Data/StackTrace through public history.

Agent request inspection should join mandatory attempt/receipt IDs with optional per-request native semantic events. Store actual redacted messages only once per chosen evidence owner; preserve mandatory Agent session/tool receipts even when observation is disabled. A final activity output does not describe each inference turn. No Context implementation is part of this recommendation.

Retention should delete optional native payload history independently of mandatory local calls, attempts, approvals, session receipts and unresolved invocation state. Deleting history must never replenish budget or permit redispatch. Native retention candidates need a Xin recovery/admission guard before instance deletion. An evidence reference is a locator, never an access capability.

## Prototypes and limitations

`tests/native_history.py` and qualification-only `HistoryProbe.cs` exercise real Release hosts, native Dapper stores, the production execution pipeline and process restart. They keep all Xin safeguards enabled. Configurations are current Exclude, native Include, semantic journal/event projection with Exclude and with Include. Repeated 2/16-step chains carry 4 KiB strings; parallel human branches suspend and restart across a strict Join. Record queries correlate native occurrence IDs with existing visits. The probe records native history page cost, process memory, native commit/allocation instrumentation and database pages. It does not implement a replacement API or disable lifecycle accounting.

The first exploratory run overlapped full qualification and is unsuitable for timing conclusions. It established: native occurrence identities match visits; ordinary logical outputs are absent even with Include; internal-state Exclude removes JournalData; explicit native semantic log entries persist independently of that filter; suspended occurrence identities survive restart. Controlled measurements and qualification status are recorded below after execution.

A full native-history replacement is deliberately deferred for review. No claim is made yet that journal-free tool limits, history retention with replay protection, new API access control, or new live notification reconnect semantics pass qualification. Existing full-suite safeguards remain the baseline. Agent/tool/background history projection needs separate focused prototype coverage; ordinary chain results cannot establish it.

## Recommended implementation sequence

1. Review this inventory and approve the ownership/API direction. Keep Stage 1 native memory as baseline.
2. Extract activity/tool admission accounting, mutation receipts and mandatory model-attempt correlation from optional history. Reuse current operational rows; add only missing fields/receipts. Test logging disabled, concurrency, restarts and deletion of optional history.
3. Implement narrow native semantic/value capture before native completion snapshots; qualify independent outcomes, functional provenance, missing/null/default, redaction, background receipt delivery, Agent multi-request correlation and failure-mode recovery.
4. Introduce bounded authorized read projections and provisional/committed notification semantics. Update the Go inspector and protocol tests together; no compatibility layer is required.
5. Remove duplicate Xin lifecycle events and observational visit payloads, then remove journal/visit structures whose dependencies have actually disappeared. Keep execution context correlation, mandatory receipts and accounting.
6. Add guarded retention, qualify hard termination around operations/approvals/receipts, strict Join/Race/loops and child recovery with history disabled/deleted. Measure end-to-end and query scaling before deciding on indexes or caching.

This sequence removes infrastructure only after its operational duties have a qualified owner. No custom scheduler, new persistence engine or history cache is proposed.

## Controlled Release observations

Raw measurements: [native history x64](benchmarks/native-history-x64.json). Same Linux x64 host, .NET 11.0.101 / runtime 11.0.1 / Elsa 3.11.0, tiered compilation disabled. Four runs of each chain; table medians exclude the first. Full qualification was stopped/completed during this controlled probe. File-based instrumentation is enabled consistently; semantic modes additionally query occurrence visibility and record notification timestamps, so their timing is **not** an estimate of an optimized production adapter.

| Configuration | 2-step wall median | 16-step wall median | 16-step history query median | Activity record pages | Native event pages |
|---|---:|---:|---:|---:|---:|
| Current Exclude | 53.27 ms | 154.55 ms | 0.583 ms | 32 KiB | 80 KiB |
| Global Include | 53.72 ms | 154.53 ms | 0.524 ms | 200 KiB | 80 KiB |
| Semantic event/journal, Exclude | 53.22 ms | 154.14 ms | 0.494 ms | 32 KiB | 124 KiB |
| Semantic event/journal, Include | 103.90 ms | 205.20 ms | 0.565 ms | 200 KiB | 124 KiB |

All configurations committed 11 native turns: eight chain invocations plus three parallel/human turns. No new commit strategy was introduced. In each configuration, Xin journal pages were 56 KiB, visit rows 404 KiB and visit-input pages 368 KiB, because the prototype deliberately retains production evidence. This identifies a credible payload-removal opportunity, not a measured replacement saving. Native instance pages were 56 KiB. Table pages and database/WAL growth are storage allocation, not physical write volume. `/proc` write counters on this filesystem do not establish physical I/O.

Each 16-step run had 20 native occurrence records and 79 Xin journal entries (including different semantics, not 79 exact duplicates). Both 2-step and 16-step transformations had empty native Outputs under Include as well as Exclude. Internal-state Include retained native Outcomes and the probe's semantic journal keys, but also ordinary context properties. Exclude retained explicit `XinProbe` workflow log events while excluding activity JournalData. All checks are executable assertions, not inferred from documentation.

The semantic runs recorded 96 activity activations and 11 `WorkflowStateCommitted` notifications. Only two activations already had persisted occurrence records, corresponding to resumed human branches; first activations had none. Every activation resolved `IWorkflowCommitTransaction` as `NoopWorkflowCommitTransaction`. Occurrence identity matched the existing Xin visit identity and remained stable across process restart. The measured gap between activation and committed notification is commit latency, not websocket delivery latency; no claim is made about an unimplemented public notification adapter.

Native commit timings, allocated bytes, GC counts, managed memory, RSS/high-water marks and raw query samples are retained. Nested persistence decorators overlap: do not add their durations/allocations. End-to-end wall time includes the harness's 50 ms polling, so sub-polling differences cannot support throughput claims. No custom-history removal variant has been benchmarked; that would first require moving its admission/mutation duties. Agent/provider latency is excluded from these chain measurements. Actual SQLite transaction count across both stores was not instrumented; source shows separate Xin writer transactions per evidence operation and native turn commits, but event count is not transaction count.

## Integration history observations

[Integration samples](benchmarks/native-history-integrations-x64.json) were collected by `tests/native_history_integrations.py`, reusing the existing real-host Debug qualification journeys for Agent child invocation, Inference child invocation, three repeated callable iterations with parallel human branches, and native background operations. These include process restart, pinned revisions, call IDs, cancellation, faults and uncertain/interrupted recovery assertions from those fixtures. They are correctness observations, not Release performance comparisons; run durations include deliberate waiting and external/provider fixtures.

The script exports counts and occurrence identities only, not private prompt/receipt payloads. It preserves all Xin accounting and evidence. This qualifies the availability of native history alongside the existing safeguards, **not** deletion of those safeguards. The production background completion receipt remains independent of optional capture. Direct native Union/JsonElement background evidence is not substituted for that receipt.

| Journey | Runs | Native occurrences | Xin visits | Model attempts | Child invocations | Visits without native record |
|---|---:|---:|---:|---:|---:|---:|
| Agent child / cancellation | 4 | 18 | 10 | 3 | 2 | 0 |
| Inference child / cancellation | 4 | 18 | 10 | 2 | 2 | 0 |
| Parallel callable loop | 4 | 48 | 39 | 0 | 3 | 0 |
| Background completion/fault/cancellation/interruption | 6 | 60 | 40 | 0 | 0 | 0 |

These are native execution occurrences, not substantive external-operation counts. The Agent's several attempts remain separately identifiable in Xin accounting despite sharing activity occurrences. The loop creates distinct child invocation/occurrence identities. Background completion and owner resumption require correlation through the original occurrence and receipt, not a new tool charge per lifecycle event. No local executable tool calls occurred in these particular history samples; external tool safety remains covered by the existing full qualification driver, not claimed as a new native evidence replacement test.


The final save-failure probe observed native workflow-history rows increasing from **12 to 16**, while the authoritative variable snapshot/declarations remained identical. This verifies the source finding about partial native commit visibility on actual SQLite. Those additional history rows must not be treated as proof that the new working state committed. No production transaction redesign is introduced to hide this distinction.

## Qualification status

Executed locally on Linux x64:

* Complete `./scripts/qualify.sh`: passed, including locked restore, Debug/Release builds, **163 .NET tests**, native Elsa/Agent Framework fixtures, service restart/recovery, typed workflows, corruption preservation, tools, budgets, approvals, session state, operational propagation, strict Join, Race, loops, module discovery, administration, package builds, installer and user-systemd checks.
* `tests/native_history.py`: all four Release capture configurations and parallel restart passed; raw measurements retained above.
* `tests/native_history_integrations.py`: Agent, Inference, parallel callable loop and background journeys passed; counts/identity observations retained above.
* `git diff --check` and Python compilation checks passed. The existing full driver includes .NET formatting verification.

The final full-driver log is `/tmp/xin-history-final-qualification.log`. Earlier exploratory runs are not used as the final qualification result; a removed production dictionary API initially exposed an unused frozen-benchmark adapter, which was removed before the final passing run. A prototype notification registration error was corrected to use Elsa's non-generic handler registration before the retained successful probe.

ARM64 server packages were cross-published, not executed on ARM64 hardware. Hosted CI and browser/Go/JavaScript suites were not rerun in this round; there are no production UI/API changes. The prior integrated native-memory candidate's hosted qualification remains documented in its report, not claimed as qualification of these new commits.

Remaining limitations: no replacement history API, no history-free admission/accounting cutover, no optional-Xin-evidence switch, no new retention policy, no public notification latency/reconnect qualification, no physical-I/O measurement, and no claim that native history alone is authoritative proof of successful checkpoint persistence. These are explicit gates for the proposed next implementation round, not hidden compatibility requirements.

## Structured payload probe

`XIN_HISTORY_STRUCTURED=1 tests/native_history.py` also passed all four configurations using explicitly typed Construct Object chains carrying two conversation-like messages (4 KiB of content). This is ordinary object/array data, not a new Context type. [Raw structured samples](benchmarks/native-history-structured-x64.json) retain allocations, GC, memory, native persistence and query measurements. No public admission limits changed.

| Configuration | 2-step wall median | 16-step wall median | Activity record pages | Native event pages |
|---|---:|---:|---:|---:|
| baseline | 53.43 ms | 154.54 ms | 32 KiB | 84 KiB |
| native-include | 53.47 ms | 154.41 ms | 352 KiB | 84 KiB |
| semantic-exclude | 53.33 ms | 205.25 ms | 32 KiB | 124 KiB |
| semantic-include | 104.03 ms | 205.24 ms | 356 KiB | 124 KiB |

As with strings, logical native-slot Outputs remained absent under Include, occurrence identity survived restart, and all results retained the expected object shape. Polling and instrumentation limitations apply equally; these small samples do not establish production throughput or a benefit from removing an as-yet unreplaced journal.
