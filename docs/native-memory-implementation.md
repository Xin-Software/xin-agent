# Native memory and persistence integration

Historical implementation and qualification report. Native working memory remains authoritative. Subsequent execution-record and diagnostic-history changes are described in [execution records](execution-records-implementation.md); the logging configuration and schema numbers below describe this report’s candidate.

Status: production integration implemented on `experimental/native-elsa-memory`; local and hosted qualification have passed for implementation candidate `560fe0cfaa59400740ae0e5649aa5b265944fabe`. The release candidate is unchanged. Results below distinguish source findings, executed experiments and outstanding checks.

## Decisions

* Native Elsa invocation-scoped variables replace the aggregate `Xin:Values` checkpoint. No runtime checkpoint cache, copy-on-write value dictionary or whole-run binding view remains.
* Keep the existing native execution-turn commit policy. Ordinary sequential transformations already share a commit boundary; additional per-activity commits increase work.
* Exclude redundant native input/output/internal-state payload logs through `WorkflowManagementFeature.SetDefaultLogPersistenceMode(Exclude)`. Native lifecycle records and Xin's governed evidence remain. The mandatory background completion receipt is an activity-context property, not an optionally logged output.
* Use a small strict operational variable driver within Elsa's existing `VariablesDictionary`, manager and commit lifecycle. No cache, alternative database, scheduler, commit strategy or value-liveness analysis is added.
* Keep callable-loop orchestration, transactional session state, invocation receipts, instance locks, governance and cancellation unchanged.

## Documentation and installed source

Reviewed the official [performance guide](https://docs.elsaworkflows.io/guides/performance), [throughput tuning](https://docs.elsaworkflows.io/guides/performance/throughput-tuning), [common properties](https://docs.elsaworkflows.io/activities/common-properties), [log persistence](https://docs.elsaworkflows.io/optimize/log-persistence), [persistence](https://docs.elsaworkflows.io/guides/persistence), and [workflow patterns](https://docs.elsaworkflows.io/guides/patterns). The tuning examples identify Elsa 3.8; Common Properties links to v2 concepts. Those pages motivate experiments but do not establish the installed API. In particular, a v2 Save Workflow Instance property is not assumed to exist on our v3 activities.

Verified against installed Elsa 3.11.0 source revision `7383ba9312889e89f39bd2d14ef688f9434d6f11`:

| Source, relative to Elsa checkout | Observed behaviour |
|---|---|
| `core/src/modules/Elsa.Workflows.Core/Middleware/Activities/DefaultActivityInvokerMiddleware.cs` | Consults activity commit strategy, then workflow strategy; no configured strategy means no per-activity commit. |
| `core/src/modules/Elsa.Workflows.Core/Middleware/Workflows/DefaultActivitySchedulerMiddleware.cs` | Drains native scheduled work. Data availability does not activate activities. |
| `core/src/modules/Elsa.Workflows.Core/Services/WorkflowRunner.cs` | Commits execution results after the native turn, including suspension. |
| `core/src/modules/Elsa.Workflows.Runtime/Services/DefaultCommitStateHandler.cs` | Transactionally persists bookmarks, native logs, variables and workflow instance; deferred work and notifications follow. |
| `core/src/modules/Elsa.Workflows.Runtime/Services/ExecutionCycleAwareCommitStateHandler.cs` | Delegates commit; does not end the execution attempt. |
| `core/src/modules/Elsa.Workflows.Core/Services/VariablePersistenceManager.cs` | Saves all active local variables. Null calls Delete. Catches load exceptions. |
| `core/src/modules/Elsa.Workflows.Core/VariableStorageDrivers/WorkflowInstanceStorageDriver.cs` | Clones payload options and converts every non-null value to JsonNode. Some write errors leave the old value; some reads return null after conversion failure. |
| `core/src/modules/Elsa.Workflows.Core/Services/WorkflowStateExtractor.cs` | Extracts native context properties and variable declarations; transient registers are not an independent durable store. |
| `core/src/modules/Elsa.Workflows.Core/Serialization/Serializers/JsonWorkflowStateSerializer.cs` | Serializes the complete native state. |
| `extensions/src/persistence/Elsa.Persistence.Dapper/Modules/Management/Stores/DapperWorkflowInstanceStore.cs` | Writes complete serialized instance state, not one SQL row per variable. |
| `core/src/modules/Elsa.Workflows.Runtime/Services/BackgroundActivityInvoker.cs` | Loads detached memory, captures output through log filtering, but captures activity-context properties independently. |
| `core/src/modules/Elsa.Workflows.Core/Contexts/ActivityExecutionContext.Complete.cs` | Releases local variable memory for completed non-root scopes. |

## Actual commit configuration

Xin configures no per-activity or periodic commit strategy. Instrumented admitted Release workflows confirmed one native commit for chains containing 2, 8 and 16 Format text activities. Native wrapper/Input/Return activities do not each force persistence. With the native `ActivityExecutedWorkflowStrategy`, those same chains made 7, 13 and 21 commits. Both strategies still use the final native runner commit.

A parallel workflow with two human bookmarks made separate turns for initial suspension and each response. Restart between branch completions preserved the first branch's value and strict Join. Native background dispatch/completion and child invocation remain separate durability boundaries; Xin's operation intents, accounting, invocation receipts and evidence transactions remain independent of native workflow-state commits.

Across twelve chain executions plus initial/first-response/second-response parallel turns, the default configuration made 15 commits, all attributed to `WorkflowRunner.RunAsync`. The per-activity experiment added 162 `DefaultActivityInvokerMiddleware` commits (177 total). Instrumented final reduced-logging medians were 0.043 ms for variable saving, 1.795 ms for native serialization and 2.360 ms for instance-store saving. These are overlapping samples across mostly completed, released scopes, not a retained-value save benchmark. The raw events record variable counts, serialized bytes and commit callers.

WorkflowExecuting/WorkflowExecuted and periodic strategies were reviewed in installed source; no additional strategy is required for the existing final-turn boundary. ActivityExecuting/ActivityExecuted can force native commits through activity/workflow metadata, but no production activity received a new override. We tested ActivityExecuted as the deliberately stronger comparison rather than assuming a documented v2 activity flag exists. Per-property logging overrides remain available to module authors; Xin's own background completion uses its mandatory receipt property.

There is no justification for adding a new commit policy to speed deterministic chains that already execute in a burst. No activity is declared replay-safe merely because its computation appears deterministic: session reads, provider expenditure and external effects retain their current admission/receipt rules. We did not enable periodic persistence, move existing intent boundaries, or make available values transient across suspension.

## Logging and duplicate payloads

The corrected configuration experiment applies the setting after native feature registration; an initial early Configure call was overridden and is not evidence of exclusion behaviour. With identical admitted workloads, Exclude reduced `ActivityExecutionRecords` pages from 286,720 to 40,960 bytes. `WorkflowExecutionLogRecords` remained 114,688 bytes. Total Elsa database size fell from 1,056,768 to 811,008 bytes in this sample. File/page growth is not physical write amplification. The short workflow latency differences are within polling/measurement noise.

Working variables, native payload logs, Xin visit evidence, individual tool/inference receipts and workflow results have different responsibilities. Removing native payload records avoids one duplicate; it does not remove mandatory receipts or governed Xin evidence. Native lifecycle information remains. Large configured-row/input/receipt properties still contribute to native state size, and governed history can exceed working-memory size.

The production background adapter writes `operationResult` to context properties. Unlike native `Output<T>` capture, this is not filtered by optional output logging. The existing running cancellation, Race, interrupted-operation and crash-after-receipt suite passed with global native payload exclusion. Future direct native background outputs must explicitly preserve their required capture; do not generalise this finding to arbitrary Elsa activities.

## Persistence alternatives and measurements

The earlier [investigation](native-memory-investigation.md) remains the source of the frozen optimized-checkpoint baseline at `f6f3db29e0d6523d731f17403246678ae667499d`. A controlled Release microprobe compares that exact implementation (now qualification-only), default native variables, and the strict native driver on the same host/runtime.

Final paired medians for 512 retained 8 KiB values:

| Operation | Optimized checkpoint | Default native driver | Strict native driver |
|---|---:|---:|---:|
| Five live reads | 0.0009 ms | 0.0008 ms | 0.0008 ms |
| Small update | 4.362 ms | 0.0003 ms | 0.0003 ms |
| Replace one large working value | 4.333 ms | 0.0223 ms | 0.0227 ms |
| Save boundary | 22.807 ms | 36.096 ms | 14.898 ms |
| Restore boundary | 20.503 ms | 52.639 ms | 19.793 ms |
| Allocated bytes/save | 8,902,042 | 33,112,600 | 30,315,946 |

These are isolated boundary costs, not throughput claims. Native terminal scopes release working values before final persistence, so these retained-value measurements overestimate some completed-workflow saves. Actual suspended workflows retain values and must pay their save/restore costs. Raw [micro samples](benchmarks/native-memory-integration-micro-x64.json), [native workflow samples](benchmarks/native-memory-integration-workflows-x64.json), and [f6f3 checkpoint workflow samples](benchmarks/native-memory-checkpoint-workflows-x64.json) are retained.

A direct JsonElement context-property candidate restored as ExpandoObject. A JsonValue cannot contain an object envelope. Both candidates were rejected rather than adding conversions or permissive parsing. The selected adaptation keeps Elsa's known `VariablesDictionary` and JsonNode representation. It uses the existing strict operational converter/options, avoids default payload conversion/option cloning, and rejects serialization errors. No dirty-value cache or selective restoration was needed. The remaining whole-instance serialization and allocation cost is explicitly retained.

## Native slot architecture

`WorkflowValues.Initialize` declares deterministic native slot identities from stable activity/output-port and run-variable IDs on the invocation's flowchart context. Declarations contain no duplicated initial payload. Initial values are applied once to live memory. Producers and assignments update their own slots; bindings use an on-demand lookup delegate and retain JsonElement values rather than stringify and reparse them. Preflight and execution share an admission lookup for the occurrence.

Public ValueSchema contracts still describe only successful T. Internal slots contain nullable `OperationalValue<JsonElement>`: an empty slot is missing; a successful null has an explicit success envelope. Failure-shaped successful objects remain successes. Expression and persistence aliases are registered explicitly; restored declarations must match the pinned graph and exact internal types.

Selected outcome IDs and continuation source IDs remain small native context properties. They are necessary functional metadata; native tokens alone cannot recover all unsuccessful Join contributions. No operational payload is duplicated in these records. Each declared output port has its own native slot; unselected ports remain absent. Existing single-output source notation resolves to the selected real port without duplicating its payload. Current admitted graphs are acyclic within one invocation; callable Loop bodies retain fresh child invocations. No new iteration correlation or liveness analysis is introduced.

Session variables still use transactional cross-run persistence. Invocation input is immutable. These overlays use individual database lookups rather than loading the full block-values table. Foreground native turns publish background results from the existing serialized individual receipt; detached jobs do not publish parent values.

## Fail-closed recovery

A strict storage driver alone is insufficient. Elsa's default variable manager suppresses loading errors, and its outer engine middleware records a load incident but may still attempt a commit. The first production corruption experiment demonstrated that a subsequent save could otherwise replace a lost entry with absence.

The strict manager excludes operational slots from permissive native loading, validates declarations against the pinned graph, and restores slots without CLR coercion. A failed restore/save poisons only that native turn, preventing any partial-memory commit. The original persisted state remains available for diagnosis; Xin's existing recovery/uncertainty lifecycle stops execution. Errors are not converted into ordinary Failure values.

The driver writes an explicit JSON-null marker for an absent slot. A missing entry is corruption, not optional absence. Serialization happens before replacing the native persisted entry and exceptions stop the native commit sequence before saving the workflow instance. No custom transaction or resumption engine is added.

Executed corruption scenarios: removed slot, unknown union case, invalid native type declaration, unsupported format, missing format marker and old aggregate-checkpoint state. Each stopped before downstream activity execution. The corruption tests run against actual restarted service hosts and SQLite, not only direct JSON converters.

## Development state

This is a pre-release representation cutover, with no compatibility execution path or migration. Existing `Xin:Values` runs are rejected. Stop the development server and select a fresh private state directory, or explicitly archive/reset the old directory. The server does not delete state automatically. Published authoring contracts remain language-independent, but obsolete suspended execution state cannot resume under the new representation.

## Qualification results and limits

The complete `scripts/qualify.sh` driver passed on Linux x64: locked restore; Debug/Release builds; 163 Release .NET tests; server cross-publishing for Linux x64 and ARM64; native Elsa persistence and Agent Framework probes; all service, workflow, cancellation, background, loop, provider-session, module, administration and registered-tool suites; format verification; packages; installer and native user-systemd sandbox checks.

Additional checks passed: 361 native Elsa scheduling assertions; the strict-driver native-memory probe (13 scenarios across four hard-terminated process lifetimes); six actual service corruption/restart scenarios; Go race tests and JavaScript graph tests; x64 web packaging/installer checks. The [strict native recovery observations](benchmarks/native-memory-strict-recovery-x64.json) retain native memory/union/presence, strict Join, structured ForEach isolation, background completion and cancellation results. All four Chromium journeys passed: packaged general authoring/monitoring, functional propagation/recovery/Join, typed external-tool authoring and testing, and independent module controls. Hosted [qualification run 48830724839](https://github.com/Xin-Software/xin-agent/actions/runs/48830724839) passed on implementation candidate `560fe0cfaa59400740ae0e5649aa5b265944fabe`: complete server driver, native x64 and ARM64 web race/tests/packages/installers, and packaged Chromium journeys. The release job was skipped as intended. This report-only follow-up changes no tested implementation.

The registered-tool suite exposed a pre-existing test race: cancellation reused a one-second timeout tool. Its dedicated cancellation fixture now has a twelve-second ceiling; the separate one-second timeout case is retained. No production cancellation policy changed.

Native ARM64 server execution has not been performed on this x64 host. Cross-publishing is not native execution. This round does not add a new hard-kill point between every deterministic transformation: existing commit boundaries are unchanged; new recovery qualification targets native slot restoration, suspended parallel branches and receipt delivery. Physical I/O attribution and sustained large admitted-workflow throughput remain unqualified.

## Measurement method and limits

Measurements ran on the same Linux x64 development host with .NET 11.0.101, Release builds and Elsa 3.11.0. The microprobe disables tiered compilation, uses five samples of ten operations, and collects outside timed intervals. It covers 16/128/512 retained values at 64/8192 bytes, repeated reads, small assignments, context-like working-value replacement, and native save/restore. Retained heap, RSS, peak memory, allocation and GC samples are included. RSS is process-wide; retained snapshots and serializer metadata remain resident, so these are not per-value memory guarantees.

Admitted-workflow runs compare the exact f6f3 checkpoint implementation in a detached worktree with this candidate. Both disable tiered compilation and use qualification-only lifecycle instrumentation. Median journal execution durations, excluding the first repetition of each chain:

| Configuration | 2 transformations | 8 transformations | 16 transformations |
|---|---:|---:|---:|
| f6f3 checkpoint | 44.74 ms | 76.22 ms | 134.88 ms |
| Native/default driver, payload logging | 46.32 ms | 73.21 ms | 121.26 ms |
| Native/strict driver, payload logging | 46.84 ms | 69.97 ms | 121.56 ms |
| Native/strict, per-activity commits | 70.39 ms | 102.03 ms | 178.48 ms |
| Native/strict, reduced payload logging (selected) | 43.03 ms | 61.59 ms | 110.79 ms |

These small samples establish commit counts and direction, not statistically established throughput gains. API polling wall time is recorded separately. Decorated save/serialization/store calls overlap and must not be summed. Process-wide allocations can include concurrent host work. Store timings include serialization and repository overhead, not SQL-only duration. Instrumentation itself writes a file. `/proc` reported zero physical write bytes on this filesystem, so physical write amplification could not be measured reliably.

For the same chain/restart workload, terminal workflow-instance pages were 634,880 bytes for the checkpoint and 81,920 for native memory; completed native scopes release their slots. Total Elsa database bytes were 1,601,536 versus 811,008 with selected logging. Xin database sizes were approximately 1.89 MB in both: execution evidence remains intentionally independent. Database/WAL sizes and table pages are in the raw samples and must not be interpreted as physical write volume.

Remaining limitations: all retained native variables are still processed at a save boundary; JsonNode snapshots allocate, and Elsa still serializes/writes the entire instance. There is no dirty tracking, selective restoration or custom lifetime analysis. Larger public graphs remain subject to unchanged admission limits. The internal microprobe exceeds those limits deliberately; it does not establish admitted throughput for such graphs. Arbitrary module-private variables using Elsa's default driver retain its native semantics; strict fail-closed checks apply to Xin operational slots. Session, inference, tool and child receipts have not been replaced by transient native memory.

The net architecture removes the aggregate checkpoint and full dictionary binding views, but adds small registration, strict-driver and load-integrity adapters. It is not claimed that total custom line count falls: these adapters close demonstrated persistence hazards while retaining Elsa's existing owner, scopes and commit lifecycle. Further persistence optimisation is deferred pending a measured production workload.

## Development baseline and integrity follow-up

The qualified implementation was fast-forwarded into `dev` at `8038cd6`; there were no divergent development changes to reconcile. Native invocation variables and the strict persistence adapters are the production baseline. `Xin:Values` appears in production only as an explicit incompatible-state rejection, not as a reader, writer or migration path. The aggregate implementation remains solely in `tests/Xin.Agent.Tests/CheckpointBaseline.cs` for reproducible comparisons.

`tests/workflow_native_memory.py` now compares authoritative SQLite variable snapshots, native declarations and format markers before and after each of the six failed restoration scenarios. Lifecycle/diagnostic changes are deliberately excluded from that comparison. A qualification-only storage-driver decorator also injects an invalid union into the real strict serializer during a resumed turn's save: the original suspended values must remain unchanged in SQLite. This tests the native commit sequence and actual SQLite state, rather than merely asserting that a converter throws. The subsequent history audit established that the installed Dapper configuration uses `NoopWorkflowCommitTransaction`: there is no claimed atomic transaction spanning all native stores. Earlier history/diagnostic writes may survive a later failure; the authoritative variable snapshot must not change. The fault injector is never registered by production hosts.

Development reset remains explicit: stop the host, archive the entire private state directory and select a new directory. Do not selectively delete variable entries or automatically retry uncertain external operations. No migration or automatic deletion is provided.

Cleanup also removes the unused string-parsing session-assignment method and the last whole `BlockValues` dictionary reader. The latter only checked obsolete `failed.*` keys, which no production path writes. Typed terminal completion now uses the native operational result or requires the explicit result slot. This does not remove session receipts or ordinary admission fields from `block_values`.

Stage 1 cleanup baseline: `0c811eb`. The full local qualification driver passed again after cleanup (163 .NET tests, service/recovery/tool/module suites, package and installer checks). All six restoration corruption cases preserved the original authoritative variables/declarations. The native save-time fault likewise preserved them; native history rows nevertheless increased from 12 to 16 because the Dapper commit coordinator is not a shared cross-store transaction. [The history investigation](execution-history-investigation.md) explains the implications for public inspection. No additional value-storage optimization or production history redesign was introduced.
