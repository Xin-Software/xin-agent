# .NET 11 and intrinsic functional workflow implementation

## Result and architecture

The implementation uses stable .NET SDK **11.0.101**, C# **15**, and retains **Elsa 3.11.0**. The framework-only qualification baseline was established before functional changes. Target frameworks, SDK pinning, lock files, CI, scripts, fixtures and module examples use .NET 11; unrelated direct dependencies were retained.

Workflow authors still declare successful contracts `T`. The internal native generic union is `OperationalValue<T>(Successful<T>, OperationalFailure, OperationalCancelled)`. A success wrapper and an explicitly versioned JSON discriminator distinguish successful application Failure objects, null/default values and operational cases. Missing remains absence of a produced value. Neither wrapper nor union schema is exported to the editor, external tools or native module authors.

Elsa owns activation, tokens, bookmarks, background work, joins, structured loops and durable execution. Xin performs common functional binding in the activity adapter. No separate scheduler, synthetic failure connections or downstream-handler graph traversal was added.

## Functional semantics

- Normal logic runs only with compatible successful inputs. Operational Failure and Cancelled bypass substantive work and preserve original provenance.
- Explicit recovery configuration can handle Failure and produce the declared successful result. It cannot recover Cancelled or confer authority.
- Multiple inputs use Cancelled before Failure, then stable input identifier ordering. Evidence retains all unsuccessful contributions; upstream completion order does not select the error. Missing required input remains a contract violation; absent optional input remains absent.
- Direct/property references, templates, construction, conversion, variable assignment, dynamic configuration and trusted callable arguments preserve operational cases. Optional fallback does not recover operational failure or cancellation.
- Single-output activities propagate naturally. Mutually exclusive multi-outcome activities require an explicit `operational` continuation. Propagation never selects a successful application outcome or activates every alternative. An operational-only Return requires no application outcome/value.
- Application rejection is still a successful declared application outcome. Unexpected exceptions remain native faults; ambiguous external effects remain uncertain.

## Cancellation, Race and recovery

Cancellation subscriptions signal occurrence-scoped operation tokens, separate from native background-job cancellation. Durable source requests are latched in native state. Late-starting subscribers observe the latch without dispatching substantive work. Safely settled cancellation publishes Cancelled and completes the native activity normally, supplying the ordinary token to strict Join.

Long-running subscribed operations use a native asynchronous Task child. Its captured completion is delivered through Elsa's native background bookmark. Only the resumed owner publishes run values or admits callable children. Native workflow cancellation remains termination. A cancellation request alone never proves that an operation stopped or can be retried.

Race selects the **first settled completion**, including Failure or Cancelled, using native scheduling identity. It records the winner before signalling explicit subscribers. A later successful loser remains successful and cannot replace the winner. The operational continuation handles unsuccessful winners. Explicit settlement is still required before Return when other work remains.

Elsa Cascade may coalesce multiple synchronous incoming completions into one activation. Qualification exposed why waiting for a second activation after ignoring an unsuccessful first arrival was incorrect. The first-completion implementation removes that implicit recovery and does not add contribution scheduling.

Recovery uses a genuine durable native completion receipt when one exists. It never replays a dispatched operation merely because its in-memory background job disappeared. Missing receipts produce interrupted or uncertain recovery as appropriate. Two ordering fixes were necessary: preserve native completion wakeups against older dispatcher suspension updates, and rearm known human bookmarks after a response-dispatch crash left the ledger marked running. Tests exercise both, including actual process termination.

## Boundaries, sessions and governance

Call Workflow and Inference preserve independently typed selected application outcomes. Inference remains one request and at most one callable invocation. Unhandled operational cases cross invocation receipts without adding public application outcomes. Agent tool results use boundary envelopes for failure/cancellation while retaining original tool-call identifiers; deterministic authors do not unpack those envelopes.

Per-tool trusted arguments, pinned callable/type/resource revisions, approvals, budgets and occurrence-scoped authority remain enforced. Propagation cannot invoke additional resources. Return checks outstanding work across the whole invocation, while operation settlement examines the owning visit and child subtree rather than unrelated parallel work.

Native Agent Framework sessions are persisted per activity with a model/provider binding fingerprint through existing transactional session checkpoints. This preserves tool-call history across turns/restart and prevents parallel Agents from overwriting each other's checkpoints. Uncommitted/failed runs cannot replace the last committed session. Provider/model configuration belongs to the activity.

Run values have one authoritative native `Xin:Values` checkpoint. Session state, receipts, governance and execution evidence remain in Xin's existing SQLite/Dapper stores. Structured Loop uses native While and a pinned child invocation per iteration, isolating values/cancellation while inheriting enclosing authority.

## Typed-only cutover and development reset

All supported workflows now require typed data, explicit token scheduling, a schema input, named terminal outcomes and explicit Input/Return activities. Built-ins, web templates, administrative test workflows and reference compositions were recreated.

Removed historical raw native importing, string arithmetic/interpolation execution adapters, single-output callable boundaries, activity-wide trusted arguments, callable-through-tool adapters, session model overrides, old gates/interactions, obsolete polling approval examples and transitional route-result fields. Native generic modules continue to declare successful `TInput`/`TResult`; protocol adapters retain only intentional textual boundaries. The common governed tool path validates contracts intrinsically.

Development database schema is **4**. Older pre-release state is rejected with a reset instruction; there is no migration or silent deletion. Stop the development server, retain source-controlled configuration/tool definitions, recreate **both Xin and Elsa execution stores**, and republish typed workflows. Old execution snapshots are not recoverable under the new representation.

## Implementation map

| Concern | Main implementation |
|---|---|
| Internal union, serializer, deterministic binding | `src/Xin.Agent.Core/OperationalValue.cs`, `WorkflowData.cs` |
| Contracts, availability, operational continuation validation | Core `WorkflowDesign.cs`, `WorkflowConnections.cs`, `WorkflowInvocation.cs` |
| Common activity execution and recovery | Elsa `WorkflowOperations.cs`, `WorkflowBlock.cs`, `ModuleActivity.cs` |
| Authoritative run memory | Elsa `WorkflowValues.cs` |
| Native background operation, cancellation and settlement | Elsa `OperationExecution.cs`, `WorkflowCancellation.cs`, `Execution.cs` |
| Durable receipts, sessions and state ordering | Persistence.Sqlite `WorkflowBlock.cs`, `RunStore.cs`, `Sessions.cs` |
| Inference, Agent and model tool boundaries | AI.Module `CallableModelActivity.cs`, `WorkflowModel.cs`, `AgentTools.cs` |
| Typed authoring and runtime display | `clients/web` inspector, graph adapter, templates and views |
| Native findings and public semantics | `elsa-port-investigation.md`, `functional-bindings.md`, `typed-workflows.md` |

## Qualification

The final complete `./scripts/qualify.sh` run exited **0** on Linux x64 (`/tmp/xin-final-full-qualification6.log`). It includes locked restore, Debug/Release builds, 144 .NET tests, native persistence and Agent Framework probes, both service smoke suites, all workflow/recovery suites, formatting verification, administration, registered tools, four server packages, checksums, x64 installer/update rejection and preservation checks, and native user-systemd qualification. Additional focused qualification executed:

| Area | Executed coverage |
|---|---|
| .NET baseline | Framework-only complete driver before union changes: 105 passing tests, native persistence, Agent Framework, services, tools, packages and installer checks. |
| Unit contracts | 144 passing .NET tests: native union round trips, successful Failure-shaped values, missing/default/null, malformed cases, binding propagation, stable multiple-input selection, transactional sessions and dispatcher wake ordering. |
| Native Elsa | 361 assertions, 41 scenarios per mode/order: parallel/conditional convergence, strict Join, bookmarks/restart, typed values, loop/cancellation investigation and operational completion. Counter mode exists only in this isolated comparison harness. |
| Functional recovery | `workflow_operational.py`, `workflow_background.py`, `workflow_cancellation.py`: bypass without effects, explicit recovery, original evidence, strict Join, live cancellation, immutable Race winners, persisted native receipts and interrupted/uncertain recovery. |
| Callable and session boundaries | `workflow_invocation.py`, `workflow_outcomes.py`, `workflow_loops.py`, `openai_session_smoke.py`: primitive/structured/null/string values, independently typed outcomes, original call IDs, human/child restart, model session restart, pinned iterations and authority. |
| Authoring and tools | Template publication, rebuilt built-in execution, independent native modules, registered tools, trusted multi-tool bindings, dynamic configuration, approvals, invalid contracts and administrative testing. |
| Browser | Four Chromium journeys: general authoring, functional binding/recovery, governed tools and independent modules. General/functional/tool journeys also use the TLS gateway. Includes Loop parent/body authoring, projected outcomes, session bindings, incompatible contracts, confirmation/restart and typed value presentation. |
| Independent client | Go tests, six JavaScript graph tests, x64 web package and installer/update checks; ARM64 web cross-package and checksums. |
| Isolation | Real Bubblewrap AI service smoke passed with admission, restart, tools, human approval and cancellation. |

The final browser logs are `/tmp/xin-final-browser-all-{main,functional,tools,module}.log`; focused native results are `/tmp/xin-final-native-ports.log`. Earlier increments and diagnostic runs remain in [the implementation log](workflow-port-implementation.md). Local `/tmp` logs are execution evidence for this development session, not committed portable test artifacts; the checked-in scripts reproduce the checks.

## Performance

The same x64 Debug fixture harness was run after other qualification stopped. These are same-host but **unpaired**, small samples, not statistical evidence of improvement or regression. Readiness and construction include 50 ms polling. Baseline is the framework-only .NET 11 increment, before unions.

| Measurement | .NET 11 baseline | Final implementation |
|---|---:|---:|
| Startup, median of 3 | 975.86 ms | 925.19 ms |
| RSS at readiness, median of 3 | 127,708 KiB | 128,036 KiB |
| Validation, 30 samples | 1.50 ms | 1.47 ms |
| Compatible binding discovery, 30 samples | 1.80 ms | 2.02 ms |
| Construction workflow including polling, 10 samples | 102.98 ms | 103.15 ms |

The observed binding-discovery difference is 0.22 ms; startup/polling and host noise prevent a causal claim. No additional service or unbounded cache was introduced. Raw samples: [baseline](benchmarks/workflow-net11-baseline-x64.json), [final](benchmarks/workflow-functional-final-x64.json).

A separate typed external-tool benchmark (20 measured repetitions after warm-up) recorded median publication **24.13 ms**, full tool workflow **64.66 ms**, block-start to governed tool-start **1.04 ms**, and tool-start to completion **28.14 ms**. Its native value checkpoint was **383 UTF-8 bytes** for this small result. These figures include existing governance/persistence work and are not a union-only microbenchmark. [Raw output](benchmarks/workflow-functional-tool-final-x64.txt).

Cooperative background cancellation measured from durable request to produced Cancelled took median **352.71 ms**, range **303.23–454.71 ms** over 10 runs, including native completion delivery and persistence. This is a current-only synthetic operation measurement, not a provider cancellation SLA. There is no equivalent baseline feature to compare. The benchmark scripts are `tests/workflow_values_benchmark.py --cancellation` and `scripts/measure-types.py <binary> --repetitions 20`.

The final packaged x64 server and web client also passed the functional Chromium journey through TLS (`/tmp/xin-final-packaged-functional-browser.log`).

## Practical limits

Cancellation remains best effort. Uncooperative external operations may complete; no rollback or retry guarantee is implied. Native missing-receipt recovery intentionally refuses redispatch. The structured validator rejects arbitrary cyclic/ambiguous graphs; it does not prove termination. Race winner order follows native scheduling rather than inventing an external wall-clock ordering.

Local integration uses deterministic model/protocol fixtures, including OpenAI/Ollama wire adapters, and real isolated executable tools. It does not qualify every commercial provider or third-party module. Native ARM64 execution requires an ARM64 machine; cross-publishing is reported separately. The local Go race detector could not run without a C compiler; CI retains `go test -race`. No production user state was migrated or reset.
