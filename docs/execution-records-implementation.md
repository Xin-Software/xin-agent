# First-class execution records

Status: production consolidation implemented and pushed to `dev`. The original consolidation qualified code candidate `7f8873a`; the review refinements below passed complete local and hosted qualification at `ad77281`. The approved ownership decision supersedes the native-history recommendation in `execution-history-investigation.md`. That investigation remains historical source evidence. Comparison baseline: `6460a25eed62f17e7c4f51a6ae70d582565c76bb`; operational separation and initial records were committed as `541482c` and `333d3e3`.

## Ownership and schema

Elsa owns scheduling, invocation memory, bookmarks, locking and durable engine state. Xin owns execution inspection and operational business records. Existing `runs` are executions; `activity_occurrences` replace visits; `attempts` are model invocations; local calls and child admission receipts remain authoritative operations. There is no new history database or event-sourced reconstruction.

Schema **6** rejects earlier development databases. Preserve the old directory for diagnosis and select a new empty `XIN_STATE` directory. No migration or automatic deletion is performed. Native memory format checks and strict persistence are unchanged. A record completion does not imply a successful native checkpoint: the execution separately reports `nativeCheckpointObservedAt`. Receipts determine side-effect settlement and delivery, not occurrence observations. No cross-database atomicity is claimed.

Removed production infrastructure: `IExecutionJournal`, `SqliteJournal`, `JournalEvent`, `ReplayGap`, journal/payload tables, trace reconstruction, sequence replay, old visit and model-call endpoints. `block_values` retains mandatory terminal/session operational state; it is not an alternate run-value store. Native variables remain the sole working-value authority. Historical probes that query old tables require their documented old baseline, not the current schema.

## Operational safeguards

Activity charges preserve the previous policy: every admitted native pipeline activation counts, including resumption, background execution and owner resumption. Engine containers count without creating authored public occurrences. Rejected admission does not charge; failure or cancellation after admission does not refund. A transactional per-execution counter replaces journal counts and includes descendants in tree limits.

Tool charges use local-call and callable-tool admission receipts, including failed/cancelled admissions. Deterministic Call Workflow does not consume model-tool budget. Repeated child delivery does not charge again. Checks and charging share SQLite transactions. A consumed approval is not proof that dispatch happened; dispatch, settlement and uncertainty remain separate fields.

Session mutations use an explicit receipt keyed by invocation and occurrence, atomically committed with the session working update. Attempt records carry mandatory occurrence identity regardless of prompt capture. Tool admission captures its owning occurrence's latest model attempt; the qualified agent loop serialises model requests within that occurrence. Deterministic tool occurrences have no model attempt. Callable tools retain their original provider call identifier. Registered framework functions do not currently expose an exact provider call identifier through this adapter; it is null rather than guessed.

## Records and evidence

Occurrences expose stable native identity, public activity identity, lifecycle, activation count, selected outcomes, operational case/behavior, timing, original failure/cancellation provenance, unsuccessful input contributions, recovery, compaction metadata and background phases. Detached execution updates the owner occurrence; it is not a second operation. Xin records the result of functional binding without executing its own propagation or scheduling logic.

Successful output evidence uses the selected public port ID. Operational propagation uses a distinct `operational` evidence port with a logical Failure/Cancelled payload and explicit case. Successful Failure-shaped objects remain success. Public evidence includes the pinned successful contract where applicable. Core failure provenance is retained even with optional payload capture disabled. Execution detail exposes terminal application outcome and operational Failure/Cancelled separately from native faults and uncertainty.

`model_evidence` replaces `model_prompts`: request and response have independent availability and bounded structured messages. Hidden reasoning, transport headers and opaque provider internals are omitted. This is observation, not the mandatory conversation checkpoint. Tool results remain optional fields of existing call receipts. Invocation/model ownership and accounting do not depend on evidence.

`evidence.capture` / `XIN_CAPTURE_EVIDENCE` controls optional activity, model and tool-result payloads. Known secrets are redacted in decoded strings/keys before storage. Each evidence item is bounded to 64 KiB; oversized payloads are marked truncated without retaining invalid partial JSON. Availability distinguishes available, notCaptured, redacted, truncated, expired and unavailable. No new runtime payload admission limits are introduced.

Owner-authorized evidence expiry rejects active, interrupted and uncertain executions. It clears only optional evidence and marks retained availability metadata expired. It preserves accounting, admission charges, mutation receipts, approvals, child receipts, mandatory terminal results and native working state. This is a manual retention foundation, not a policy scheduler or automatic deletion engine. Sensitive user content requires an explicit evidence-capture decision; known-secret redaction is not a general classifier for private content.

## Inspection and live updates

`IExecutionRecords` provides the reusable owner-authorized query surface. REST `/v1/executions` and JSON-RPC `execution/*` expose execution, occurrence, model, tool and child pages with opaque scoped keyset cursors; default 50, maximum 100. Evidence retrieval is separate. Existing interaction, resource-usage, artifact and approval operations project their existing authoritative entities. Read-only inspection remains distinct from cancellation, response and evidence-expiry commands. See `api.md`, `openapi.json` and `rpc.schema.json`.

The per-execution `record_revision` advances once in a record transaction. Rollback rolls it back. WebSocket `execution/changed` and SSE `/v1/executions/{id}/changes` poll committed revisions, including an initial snapshot on every connection. This is invalidation, not another event store. There is no global ordering or replay guarantee. Reconnect subscribes and fetches authoritative records; transient previews are provisional. Notifications can precede an independent native commit, so they do not assert native durability.

The Go inspector now queries occurrences, selected outcomes, optional port evidence, model messages, tool receipts and child pages. Graph highlighting derives from current occurrences. Reconnection refreshes snapshots, retries unavailable servers with bounded backoff and preserves a partially entered human answer. The CLI follows current execution records instead of replaying a journal.

## Elsa diagnostics

`logging.engine_history` / `XIN_ENGINE_DIAGNOSTICS` defaults false. Only the installed activity-record and workflow-log `ILogRecordSink<T>` implementations are replaced with no-op sinks. Native commit handling, variable persistence, workflow instances, bookmarks, completion receipts and locking remain enabled. Diagnostic mode re-enables lifecycle history but keeps optional input/output/internal-state capture excluded. Mandatory individual background receipts remain in activity context properties and are independent of evidence settings.

## Controlled performance comparison

Raw samples and environment metadata: `measurements/execution-records/`. `tests/execution_records_benchmark.py` uses Release builds, the same host/runtime, tiering disabled, fresh state per scenario and eight executions (first excluded as warmup). No inference or external operation latency is involved. Measurements preceded the last model-association/child-pagination additions, which these deterministic workloads do not exercise.

Median wall time in milliseconds, including admission, transport and 2 ms polling:

| Scenario | Baseline journal + native history | Records + native diagnostics | Records, minimal diagnostics | Records, no optional evidence |
|---|---:|---:|---:|---:|
| 2 sequential transformations, 64 B | 33.02 | 37.41 | 25.71 | 29.50 |
| 16 sequential transformations, 64 B | 123.70 | 123.70 | 64.95 | 66.23 |
| 16 sequential transformations, 4 KiB | 122.80 | 132.47 | 70.79 | 67.03 |
| 4 parallel branches + Join, 4 KiB | 54.22 | 58.30 | 38.21 | 38.91 |

The substantial observed improvement is associated with disabling redundant native history; structured records alone do not establish a throughput improvement. Small differences are not treated as statistically significant. Query medians for the 16-activity workload were approximately 4.9 ms for an old trace page and 2.0 ms for an occurrence page, but these are different payloads, not equivalent-event-query benchmarks.

After eight 16-transformation/4-KiB executions, allocated Xin database pages were 2,019,328 B baseline, 1,888,256 B with records/evidence and 614,400 B without optional evidence. Allocated native database pages fell from 765,952 B to 417,792 B with native history disabled. Baseline contained 632 journal rows plus 456 payload rows; candidate contained 144 occurrence rows and 288 evidence rows. These are row counts and allocated database sizes, **not transaction counts or physical write volume**. WAL size is affected by recycling/checkpointing and is not a write-amplification measurement.

Limitations: no allocation/GC profiler, physical-write instrumentation, live-notification latency benchmark or complete Agent/model/tool throughput comparison was executed by this probe. RSS/peak samples are process-level, not retained managed-heap measurements. No broad long-running-context performance claim follows from these small admitted workloads.

## Qualification ledger

The prior hosted foundation run `48854722347` passed framework qualification and native x64/ARM64 Go jobs; its packaged browser job failed waiting for a child interaction after restart. It was not an overall successful run.

During this cutover, 175 .NET tests, Go tests and six JavaScript graph tests passed. Added checks cover transactional revision rollback, evidence redaction including JSON escapes, model evidence truncation/expiry independent of accounting, and revision persistence. A further model/tool association test is included in final qualification.

Focused local x64 journeys passed functional propagation/recovery, mixed unsuccessful Join inputs, native background faults and interrupted cancellation, evidence-disabled background recovery with zero native history records, strict scheduling, callable delivery/crash recovery and core service restart/reconciliation. The full Chromium authoring/inspection journey passed, including nested human interaction across server restart. These focused runs preceded the final pagination/port-evidence additions and must not be substituted for the final full run.

A second in-progress driver reached background qualification, but its newly strengthened Race metadata assertion ran against binaries built before that metadata addition; it is not counted as a final pass.

The first full driver passed through native-memory corruption, scheduling, functional propagation, background recovery and loops, then stopped at an obsolete transcript assertion expecting a journal event label. The assertion was updated to the settled tool record. Final full-driver, packaged browser and hosted candidate results are recorded below. Native ARM64 .NET execution is not available locally; cross-publication is not hardware qualification.


### Final local candidate

Code candidate `7f8873a` (consolidation `7274623` plus the advertised record-page limit) is pushed to `dev`. The local full driver completed successfully (`/tmp/xin-record-frozen-qualification.log`), including 176 Release .NET tests, locked builds/restores, framework fixtures, all service/workflow/recovery journeys, module authoring, administration, registered tools, x64/ARM64 cross-packages, installers and native x64 user-systemd checks. The later capability-field rename and child uncertain-timestamp correction are covered by the hosted build; local package builds also include them.

The rebuilt Go client passed Go tests and all six JavaScript tests. The full Chromium journey passed (`/tmp/xin-record-frozen-browser.log`), including child confirmation after server restart, model request/response inspection and port evidence. Local native x64 web packaging and installer checks passed. Local Go race testing remains unavailable without a C compiler; hosted native x64 and ARM64 web jobs passed race tests, packaging and installer checks.

Hosted run `48866059619` was intentionally cancelled after the final capability-field correction. Replacement run [48866218717](https://github.com/Xin-Software/xin-agent/actions/runs/48866218717) qualifies `7f8873a`; all four qualification jobs passed: framework, native x64 web, native ARM64 web, and packaged Chromium. The release job was correctly skipped on `dev`. No release or merge to main has been performed.


### Completion and limits

Hosted [48866218717](https://github.com/Xin-Software/xin-agent/actions/runs/48866218717) passed on exact code revision `7f8873ac48b2427f8e1be0a9e255eff8169bef2e`. The packaged-browser job successfully exercised the formerly failing child-confirmation restart journey. Subsequent commits update documentation only.

Remaining limitations are explicit: native ARM64 .NET execution was not performed; registered function calls expose their owning model attempt but not an exact provider call ID; evidence retention is an explicit expiry command rather than a scheduled policy engine; optional user-content capture is not a general sensitive-content classifier; and the performance probe does not establish allocation, GC, physical-write, model/tool throughput or notification-latency improvements. No Context implementation, runtime introspection catalogue or unrelated release work was added.

## Review refinements (December 2026)

The review confirmed that terminal-only parent invalidation missed non-terminal child status. `Change` now invalidates the immediate parent on every child lifecycle update. This covers deterministic child and callable-tool projections without invalidating every ancestor for ordinary observations. Interaction publication, response, expiry and cancellation invalidate ancestors, matching the descendant interaction query. Inference reservations and settlements invalidate ancestors for inclusive usage. Terminal outcome/operational receipt changes invalidate immediate parents; result consumption already invalidates the owner. Evidence capture/expiry remains local because parent projections do not include child payload availability. Reason updates now invalidate their execution. All invalidation is collected and applied once per execution inside the existing transaction; rollback discards it. No notification journal or new dependency tracker was introduced.

The checkpoint observation remains a timestamp. It does not identify a record revision or imply that every visible occurrence was incorporated into native state. The inspector now explicitly explains this. Persistence-failure qualification compares authoritative native values, public status and the unchanged last successful checkpoint timestamp while allowing later occurrence observations. Settled receipts, consumed results and committed terminal results retain their independent semantics and recovery safeguards.

Public provenance and background phases now have small domain records, including operational origin, evidence references, input contributions, recovery, cancellation/Race winner and compaction. Effective model binding is exposed with typed common fields and extensible provider options. The common operational-result capture uses a typed operation and enum instead of constructing/interpreting event-name strings. Remaining small semantic dispatch cases are retained where rewriting them would be mechanical rather than a correctness improvement. No metadata hierarchy or parallel history implementation was added.

One payload capture function now owns decoded-secret redaction, the 64 KiB bound and availability classification for activity, tool and model evidence. Activity execution, mandatory accounting and receipts remain outside that function. Future category selection can be added at this boundary; category-specific capture, sensitive-content policy, Context selection and independent category retention remain future work. This round adds no workflow/activity configuration, retention scheduler or new storage system.

Qualification results for this refinement are recorded below. No new performance benefit is claimed; this round closes correctness and public-contract findings rather than changing persistence scheduling or storage architecture. Native ARM64 server execution remains a separate deployment requirement.

Model reservation also invalidates executions sharing the root call budget: `execution/metrics.remainingCalls` exposes that shared budget on descendants and siblings. Settlement invalidates ancestors for inclusive usage; optional model evidence remains local. This is projection-specific invalidation, not general ancestor or tree propagation.


### Refinement qualification

Code candidate: `ad77281` (runtime changes in `3fb7eac`, qualification consumer adjustments in `ad77281`).

- Complete local `scripts/qualify.sh`: passed, exit 0, including 185 Release .NET tests, framework/native-memory probes, service recovery, all workflow suites, modules, administration, registered tools, x64/ARM64 cross-packages, installer failure/preservation checks and native x64 user-systemd sandbox.
- Focused checks: parent/direct-child and callable-tool state invalidation; nested interaction/usage projection; shared-budget sibling invalidation; absence of unrelated evidence invalidation; transactional rollback; real SSE and WebSocket reconnect reconciliation; REST/RPC record parity and OpenAPI/RPC field consistency. All passed.
- Native serialization-failure qualification confirms a non-null prior successful checkpoint, unchanged checkpoint observation, later activity observations, accurate unsuccessful execution status and unchanged authoritative native working values/declarations. Corruption and failed-restoration preservation tests remain included.
- Local Go tests, six JavaScript graph tests and the full Chromium authoring/inspection/restart journey passed. The Go inspector consumes the structured JSON fields directly; it requires no second DTO conversion layer.
- An initial local driver run caught test assertions that counted now-null provenance fields as observations. Those consumers were corrected to test non-null observations; the final complete rerun passed. Hosted run `48880366334` was cancelled and superseded, not counted as successful qualification.

No additional schema reset is needed beyond the existing schema-6 cutover. No performance improvement is claimed for this refinement. Category-specific evidence capture, sensitive-content policy and category retention remain future work. Native ARM64 .NET server execution remains unqualified; cross-publishing and native ARM64 Go qualification are separate results.


Hosted qualification: [run 48880604864](https://github.com/Xin-Software/xin-agent/actions/runs/48880604864), code candidate `ad77281`, passed all qualification jobs: complete server driver; native Linux x64 and ARM64 Go race/JavaScript/package/installer jobs; packaged-server and packaged-client Chromium journeys. The release job was correctly skipped on `dev`. Native ARM64 .NET server execution was not performed. The subsequent report-only commit does not change the qualified code.
