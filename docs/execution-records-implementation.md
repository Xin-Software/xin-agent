# First-class execution records

Status: implementation in progress. This direction supersedes the native-history ownership recommendation in `execution-history-investigation.md`; its source findings and measurements remain historical evidence. Baseline: `6460a25`.

## Ownership and cutover

Xin owns execution records. Elsa owns scheduling, invocation memory, bookmarks and durable engine state. Existing runs become executions, existing visits become occurrences, attempts become model invocations, and local-call/invocation receipts remain authoritative operations. No parallel history database or event-sourced reconstruction is planned.

Schema 5 rejects prior development databases. Preserve the old state directory for diagnosis and use a new empty state directory; do not delete state automatically. Native persistence and its format checks remain unchanged.

## Admission semantics

Activity budget charges preserve the existing policy: every admitted native pipeline activation counts, including bookmark resumption, background execution and owner resumption. This is deliberately not a count of distinct occurrences. A rejected activation does not charge; an admitted activation remains charged if its operation fails or is cancelled. A small per-execution counter replaces journal counting. Admission check and charge share one SQLite transaction; tree limits include descendants.

Tool budget charges use existing local-call and child invocation receipts. A local service call now also obtains a local-call receipt. Failed and cancelled admissions remain charged. Callable children charge only when admitted as tools, not deterministic Call Workflow. Repeated delivery of an existing child invocation does not charge again. Concurrent admission checks serialize through SQLite transactions.

Session mutations have a dedicated receipt keyed by execution and occurrence, committed atomically with the invocation's transactional session working value. Optional visit output is no longer the receipt. Model attempts contain their mandatory activity and occurrence identities even when prompt evidence is absent; concurrency and uncertainty queries use attempts directly.

## Consistency

Record persistence, native checkpoint confirmation and side-effect settlement are distinct facts. Activity completion is an observation, not proof of a native checkpoint. Operation receipts remain authoritative for safe recovery. No cross-database atomicity is claimed. Live record-change messages should follow their record transaction; transient progress is provisional. Reconnect retrieves bounded authoritative records instead of replaying a durable journal.

## Remaining stages

Consolidate visits and lifecycle into occurrences; add selected outcomes and functional provenance without reinterpreting value shapes. Project existing attempts, tool receipts, child receipts and interactions through an owner-authorized bounded query service. Separate payload capture and expiry from mandatory records. Replace REST/JSON-RPC inspection and Go inspection together. Remove journal reconstruction/replay only after its consumers have moved. Reduce native diagnostic sinks independently of mandatory bookmarks, variables, background receipts and engine state. Qualify retention, concurrency, recovery, client journeys and full packaged execution before claiming completion.

## Implemented record foundation

The existing `block_visits` entity is replaced by `activity_occurrences`; `visit_inputs` and the visit output column are consolidated into `occurrence_evidence`. There is no second copy of the visit table. Occurrences expose native identity, public activity identity, status, activation count, observation timing, selected outcomes, functional case/behavior, provenance and background phase observations. Detached native operation contexts update their owner's phase metadata rather than creating independent public occurrences. Engine container activations remain charged but are not authored activity occurrences.

Attempts now carry provider/model binding, occurrence identity, start/settlement timing, duration and finish reason. Local-call receipts carry tool identity, status and timing. An uncertain end observation does not acquire a settled timestamp, and late failed delivery cannot regress an already completed local receipt. Existing child admission/consumption and approval stores remain unchanged.

`IExecutionRecords` is separate from the old journal interface. Owner-authorized record queries use bounded keyset pagination (default 50, maximum 100), not event reconstruction. REST `/v1/executions` and JSON-RPC `execution/list`, `execution/detail`, `execution/occurrences`, `execution/occurrence`, `execution/value-evidence`, `execution/models`, and `execution/tools` expose the initial record projections. Native checkpoint observation is reported separately on an execution; it is not a per-occurrence durability assertion. Child-call/tool unification, complete model response evidence, logical per-port evidence projection and the final consumer cutover remain unfinished.

## Evidence and diagnostics

`evidence.capture` (`XIN_CAPTURE_EVIDENCE`, default true) controls optional activity, prompt, tool-result and journal payload capture. Activity evidence records distinguish available, not captured, redacted, truncated, expired and unavailable. Individual activity evidence over 64 KiB is marked truncated without retaining malformed partial JSON. This does not change runtime payload admission limits. Expiry refuses active, interrupted or uncertain executions and preserves admissions, mutation receipts, accounting, approvals, native state and child receipts. Model/tool evidence availability needs further refinement to distinguish expiry from non-capture in their public projections.

`logging.engine_history` (`XIN_ENGINE_DIAGNOSTICS`, default false) selects native diagnostic persistence. The disabled configuration replaces only the two installed `ILogRecordSink<T>` implementations. `DefaultCommitStateHandler` still persists bookmarks, variables and workflow instances and clears diagnostic buffers. Native payload/internal-state capture remains Exclude in diagnostic mode. Mandatory background context receipts are unchanged. No Elsa fork, storage driver or custom commit schedule is introduced.

## Incremental qualification and remaining work

The operational-separation commit is `541482c`; its 168-test .NET suite passed. Additional record tests cover occurrence identity across resumption, failure provenance, paging, ownership, null evidence and capture-disabled behavior. The record foundation currently passes 172 .NET tests.

`tests/execution_records.py` reuses the existing native background qualification with evidence and engine history disabled. It passed fault/cancellation/interruption/restart scenarios, bounded public queries, owner/background correlation, absence of optional payloads and zero rows in both native history tables. This is local x64 qualification, not hosted CI or ARM64 execution.

The full local qualification driver passed (`/tmp/xin-execution-records-final-qualification.log`): locked restores/builds, framework fixtures, service/restart/recovery, workflows, the new evidence-disabled record journey, administration, registered tools, package builds, installers and native user-systemd checks. The final focused .NET run passed 172 tests. Linux ARM64 was cross-published, not natively executed locally.

Go tests and all six JavaScript graph tests passed. The Chromium functional-authoring journey passed typed templates, confirmation, failure recovery/propagation and strict Join using the independent Go client. Local Go race qualification could not run because this workspace lacks a C compiler; plain Go tests used verified Go 1.25.0. Hosted qualification is pending. No new web record-inspector journey is claimed because the consumer cutover is unfinished.

An earlier full-driver run reached module qualification and then caught whitespace in an in-progress edit; that run is not counted as a completed pass. No controlled performance improvement is claimed for this intermediate candidate.

This is an intermediate implementation, not completion of stages D–F. The Go inspector, generic journal/trace/replay consumers and generic lifecycle journal still require coordinated cutover. The legacy journal remains temporarily to keep those consumers and existing qualification assertions working, not as a second intended architecture. Do not claim write-volume reductions, completed history removal, notification reconciliation, a final retention API or full model/tool/child inspection parity yet. Controlled baseline comparisons, browser journeys and hosted qualification are still required after the consumer cutover.
