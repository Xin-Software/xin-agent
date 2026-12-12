# Context refinement and native completion delivery

Baseline: `777244f4ea20b8cccfa613e297cb2341e8aa128f` (.NET SDK 11.0.101, Elsa 3.11.0, MEAI 11.0.1). This round retains all five AI activities, native scoped values, explicit Custom Context ownership, operational accounting and durable completion receipts. Production candidate: `a131da1d16d2e940eaf70aaa0d4a51d8aaeb8b95`. Qualification results appear below.

## Correctness boundaries

The portable Context structural validator already rejects duplicate properties in the envelope, messages, content and declared argument objects. Its additional-property validator also traverses arbitrary logical result/argument JSON: maximum depth 12, 64 object properties and 256 array elements, with finite supported numeric representation. Additional result fields are logical data, not a second Context schema. New adversarial tests cover duplicates nested inside arrays and objects, oversized collections, excessive depth, malformed fields, empty messages and existing call/result sequencing. Ordinary null, zero, false, empty strings and heterogeneous arrays remain legitimate tool-result data. No new tool-result object contract is imposed.

Empty Context remains valid intermediate data (including an identity workflow input), but provider submission now requires at least one message. Pending function calls remain valid intermediate data; a model request requires corresponding results. All call IDs remain unique across the current Context. Multiple calls in one assistant message can be resolved by corresponding tool results in any order; an intervening non-tool message while calls remain outstanding is rejected.

Context-management native child termination without an operational receipt now throws an execution/integrity exception instead of manufacturing `context_management_unsuccessful`. Explicit operational Failure/Cancelled still propagate; a completed but unselected application outcome remains an operational transformation failure. Invalid receipts and interruption/uncertainty remain fail-closed. Neither case falls back to old Context or dispatches inference. Equivalent Agent callable boundaries reject native child termination instead of supplying a recoverable model-facing fault result. Native termination is not relabelled as safely settled cooperative cancellation.

## Provider capability boundary

Xin's installed OpenAI and Ollama connectors both use the OpenAI Chat Completions SDK and MEAI adapter; this is not a Responses API implementation. The pinned adapter source is [OpenAIChatClient at the package commit](https://github.com/dotnet/extensions/blob/1e8c914781cf8378f3bbb547bcb024518a2be74c/src/Libraries/Microsoft.Extensions.AI.OpenAI/OpenAIChatClient.cs).

The adapter maps text, tool calls, audio, refusals, annotations and recognized non-standard reasoning fields into MEAI content. Xin supports text, function calls/results and bounded inline user images. Unsupported content, annotations, informational calls, parse exceptions, author names and additional metadata are rejected. Ordinary response/message IDs and timestamps are observational, not conversation handles. Usage stays in accounting. Conversation IDs and continuation tokens remain forbidden for Custom activities.

RawRepresentation is not always hidden history: the installed adapter attaches ordinary SDK completions, tool calls and content parts. Rejecting all raw representations would reject ordinary qualified HTTP responses. Xin accepts only these audited carrier types, validates their portable wire fields and rejects unknown message/function fields. Original function-argument JSON is validated before dictionary conversion can hide duplicate keys. Unknown carrier types are rejected. None of these CLR objects are persisted into public Context.

This is deliberately conservative. Vendor-specific signatures, opaque continuation, reasoning protocols, Responses API state, audio/video output and annotated responses are not qualified. Actual fixture HTTP requests and round trips establish adapter behavior, not compatibility with every commercial model or local server. A protocol already discarded below the SDK boundary cannot be reconstructed by Xin. Providers requiring such fields require separate adapter qualification; Custom activities do not claim universal provider transparency.

## Capacity inventory and recommendation

| Boundary | Unit and current constraint |
|---|---|
| Context | 65,536 serialized UTF-8 bytes; 128 messages; 32 parts/message |
| Text/base64 schema fields | 8,192 Unicode scalar values (not UTF-8 bytes or CLR UTF-16 length) |
| Logical JSON | Shared depth/property/collection/numeric bounds above |
| Context-bearing typed envelope | 131,072 UTF-8 bytes; each contained Context still 65,536 |
| Ordinary typed values | 16,384 UTF-8 bytes and their declared structural constraints |
| Public HTTP/RPC ingress | 65,536 bytes including protocol envelope (tool registration has a separate bound) |
| Provider request budget | Configurable activity/model `contextBytes`, default 12,000; includes serialized MEAI messages, tool declarations and schema overhead, not just portable Context |
| Provider context window | Tokens; not inferred from serialized bytes |
| Per-request output | `maxOutputTokens`/profile OutputCap; separate from Context and final text bounds |
| Non-stream provider response transport | No separate Xin byte ceiling before SDK deserialization; successful Context/result validation occurs afterward. A requested token cap is not a hard local HTTP buffering bound. Streaming has its existing separate aggregate bound. |
| Inference accounting | Input/output reservations and cumulative token/call budgets; optional settled-reservation reuse |
| Native slots/background receipts | Internal native state and individual serialized receipt; no separate String conversion admission policy |
| Callable boundaries | Shared successful contract validation and Context-bearing envelope bounds |
| Evidence | Optional 64 KiB per item, independent from working values and mandatory receipts |
| Managed sessions | Existing explicit MAF session/checkpoint limits; Custom has no implicit MAF session history |

A correction counts the expanded provider response schema (including nominal Context projection) in UTF-8 bytes rather than counting the author schema in UTF-16 characters, and retains it when managed-history compaction recalculates the request size. Request bytes are a conservative framework serialization budget, not exact HTTP wire bytes or a tokenizer. Model profile InputCap and ContextBytes additionally enforce a conservative reservation relationship; this does not establish a provider token window.

The ingress envelope can prevent admission of an otherwise maximum-sized Context, and a full Context plus response can exceed a provider's configured request budget. The current limits are intentionally not all increased in this refinement. Coding workloads with long files/tool results will encounter the per-text bound before the nominal Context limit; inline images are especially constrained by base64 expansion. Recommended follow-up: one explicit deployment capacity policy for portable Context, logical field sizes and ingress envelope overhead, with separately configured provider request/token ceilings and evidence bounds. Increase it only with large-value persistence, transport and concurrent-memory qualification. Avoid describing any byte ceiling as a model context window. Existing `contextBytes` and operational budgets remain the supported configurable controls.

## Native source and execution timeline

Pinned Elsa source at `7383ba9312889e89f39bd2d14ef688f9434d6f11`:

- [BookmarkQueueWorker](https://github.com/elsa-workflows/elsa-core/blob/7383ba9312889e89f39bd2d14ef688f9434d6f11/core/src/modules/Elsa.Workflows.Runtime/Services/BookmarkQueueWorker.cs)
- [DistributedBookmarkQueueWorker](https://github.com/elsa-workflows/elsa-core/blob/7383ba9312889e89f39bd2d14ef688f9434d6f11/core/src/modules/Elsa.Workflows.Runtime.Distributed/Services/DistributedBookmarkQueueWorker.cs)
- [BookmarkQueueSignaler](https://github.com/elsa-workflows/elsa-core/blob/7383ba9312889e89f39bd2d14ef688f9434d6f11/core/src/modules/Elsa.Workflows.Runtime/Services/BookmarkQueueSignaler.cs)
- [StoreBookmarkQueue](https://github.com/elsa-workflows/elsa-core/blob/7383ba9312889e89f39bd2d14ef688f9434d6f11/core/src/modules/Elsa.Workflows.Runtime/Services/StoreBookmarkQueue.cs)

Admission is a Xin transaction and wake signal. The Xin dispatcher acquires a run lease and native workflow client; Elsa's distributed runtime locks the instance before restoration. Activity activation validates/resolves Context; optional management uses ordinary child invocation and replaces the owner slot on successful consumption. Custom schedules an AsyncOperationBlock. Elsa creates the native background job and bookmark, commits the owner state, then releases deferred work. The local native job worker invokes a detached execution context. GuardedClient validates/maps input, reserves a model attempt, sends HTTP, records response usage and settles the attempt. The detached activity serializes one completion receipt in context properties. Elsa captures it, persists the bookmark queue item, and signals the bounded native channel.

The bookmark worker receives that signal, applies its processing throttle, acquires its native queue lock and processes pending items. The native runtime acquires the workflow instance lock and restores the owner; the completion middleware supplies captured properties. Xin's owner callback validates the receipt and publishes Context, then schedules tools/management/another request or returns. Native state is committed. OperationResumed marks the run for Xin reconciliation after the commit; the dispatcher observes terminal state or the next durable suspension. The client retrieves committed Xin records. Neither a provider response nor an observed activity completion alone proves native checkpoint durability.

`CompletionProbe` decorates the genuine native queue and processor and observes activity pipeline/commit/background notifications in a qualification executable only. It does not process jobs or schedule execution. Stopwatch timestamps correlate in-process phases; HTTP fixture timing is a separate process clock domain (same-host Linux monotonic clock in this experiment), not a claim of cross-host clock synchronization. Native job queue dequeue is bounded by deferred commit and detached activity entry; mapping/reservation/settlement are contained in that operation interval rather than each having a new production instrumentation hook. Trace files identify what is measured and what is source-established.

Managed Inference normally executes inside the owning turn. Custom always uses the existing detached native operation to permit independent branches, cooperative operation cancellation and durable loop/child suspension. Both use GuardedClient reservation, timeout, authority and uncertainty accounting. They are not equivalent scheduling benchmarks. This round does not move Custom inference into the owner turn or alter intent/receipt boundaries to obtain lower latency.

## Measurements and qualification

Raw samples and executable probes are under `docs/measurements/context-refinement/` and `tests/context_*performance.py`. Release builds use the same host and tiered compilation setting. Client inspection remains at 2 ms; cold samples are separately identified. Process CPU ticks and /proc I/O are not SQLite transaction counters. File/WAL growth is not physical disk traffic. Instrumented traces add observational overhead and are separate from uninstrumented comparisons.

The selected throttle, measurements and qualification results follow.

### Candidate selection

The selected candidate uses the native distributed worker with `processThrottle = TimeSpan.Zero`. `CompletionWorker` only supplies that constructor parameter through the native runtime worker factory. It does not override processing, locking, signalling, persistence, retries or periodic recovery. `XIN_BOOKMARK_THROTTLE_MS` (0–500) permits controlled operational rollback/comparison; default zero is specific to the existing single-host SQLite deployment. Removing the throttle does not make the worker poll: it still awaits the bounded native signal channel. Xin's existing external maintenance fallback and Elsa's durable-queue recovery remain enabled.

The initial HTTP loop probe used Python HTTP/1.0 connection closure and exposed a reproducible `HttpIOException: response ended prematurely` under an eight-run burst. Xin correctly recorded an uncertain attempt and did not retry it. This was not evidence of a queue ownership failure. The performance fixture now uses persistent HTTP/1.1 connections and a sufficiently bounded accept backlog; its first corrected zero-throttle burst completed all eight executions. Exploratory traces remain identified separately from final controlled measurements.

### Timeline interpretation

| Requested boundary | Evidence in the probe / authoritative source |
|---|---|
| Admission and client completion | Monotonic submit/terminal-read interval, admission round trip, Xin run timestamps |
| Native dispatch and activation | Activity pipeline entry (Workflow, Flowchart, public activity) |
| Context preparation | Custom activity and detached operation intervals; separate Context mapping microbenchmark |
| Context-management execution | Ordinary child run/activity/commit events and model-attempt records |
| Background scheduling and initial commit | Native AsyncOperationBlock owner entry and `state.committed`; scheduler source establishes deferred publication |
| Job dequeue and detached execution | Detached AsyncOperationBlock entry; includes restoration before entry, not a dedicated queue-dequeue timestamp |
| Reservation, provider and settlement | Attempt started/settled/duration records, actual HTTP fixture arrival/response timestamps |
| Receipt construction/publication | Detached exit, `enqueue.begin`, `enqueue.persisted-signalled` |
| Completion processing | `queue.process.begin/end`, correlated owner AsyncOperationBlock entry and `background.completed` |
| Authoritative publication and native checkpoint | Owner callback interval, Return entry/exit, subsequent native committed notification |
| Xin terminal observation / client visibility | Final run updated timestamp and terminal inspection response |

The probe deliberately does not claim independent nanosecond measurements for all substeps. Mapping, token reservation and receipt serialization occur within measured operation boundaries. Native queue processing timestamps are batch boundaries; under concurrency a batch can already be running when an item is added. Enqueue-to-owner-completion includes native instance restoration and callback work as well as queue waiting. These limitations prevent attributing all remaining latency to a particular uninstrumented substep.

### Controlled results

Intel i5-8400 Linux x64; Release/.NET 11.0.1, SDK 11.0.101; tiered compilation disabled. `baseline-single.json` executes the exact approved commit from an isolated checkout. `candidate-single.json` changes only the native throttle between configurations. Each has 12 samples per Custom activity, with the first excluded as cold. Combined warm median (milliseconds):

| Configuration | Single request |
|---|---:|
| Exact approved baseline | 516.2 |
| Candidate, 500 ms | 516.5 |
| Candidate, 50 ms | 65.8 |
| Candidate, 10 ms | 55.1 |
| Candidate, zero | 54.0 |

The unchanged-throttle candidate agrees with the exact baseline. Removing the throttle removes approximately 462 ms in this workload without moving inference into the owner turn. Remaining native dispatch, persistence and reconciliation overhead is real; this is not a claim of zero-cost background execution.

The HTTP loop probe uses three runs per case (two warm), ordinary callable tools, and an identity Context-management child before each request in the ten-request case. Instrumented warm medians:

| Throttle | 1 request | 5 requests | 10 requests + manager | 20 requests | Eight concurrent five-request executions |
|---|---:|---:|---:|---:|---:|
| 500 ms | 513.6 | 2,589.4 | 5,193.8 | 10,410.6 | 3,183 |
| 50 ms | 87.4 | 4,376.9 | 10,071.6 | 15,859.5 | 7,586 |
| 10 ms | 56.8 | 360.1 | 1,207.0 | 1,724.6 | 9,298 |
| Zero | 55.3 | 359.1 | 1,208.1 | 1,765.2 | 1,889 |

All final burst executions completed. Differences between 10 and zero on sequential cases are small/noisy; the concurrency difference is substantial. Throttled callbacks can encounter the native queue lock's two-second retry, visible in delivery tails; zero runs directly through the awaited signal loop. A separate diagnostic run enabled native debug logging: the 50 ms worker emitted 12 explicit “Could not acquire lock … scheduling a local retry in 00:00:02” messages, while zero emitted none for the same three five-request runs plus eight-run burst. This confirms the lock-retry source rather than inferring it only from a two-second duration. Those diagnostic runs overlapped other qualification and are not used as controlled latency samples (`native-lock-retries.json`). No native retry or lock code was changed.

The throttle belongs to native bookmark completion processing, not Context or the workflow invocation as a whole. Each Custom model request and each detached local-tool operation crosses that boundary. A deterministic callable child or Context manager uses the existing invocation receipt/dispatcher path and does not inherently add another background-completion throttle; a child containing a Custom AI or other asynchronous activity does. Managed Inference ordinarily stays in the owner turn. This distinction is established by the activity/source paths and the measured repeated-request traces; no separate registered-tool latency claim is inferred from the callable-only benchmark.

Across 148 model completions per configuration, median / p95 persisted-enqueue-to-owner-completion milliseconds were 446.0 / 495.2 (500), 228.3 / 2,067.6 (50), 12.4 / 2,002.2 (10), and 12.8 / 242.4 (zero). The zero p95 includes concurrent restore/callback work. Every configuration recorded **484 native commits** for the same workload: durability boundaries did not disappear. Queue batch starts increased from 115 to 376 when coalescing was removed. This is additional active-work queue inspection, not idle polling, and is a trade-off rather than a free optimization.

Five-second idle observations were 1/3/2/1 CPU ticks for 500/50/10/zero, at 100 ticks/second; read syscall counts 20/20/21/20, with no increments in `/proc/PID/io` read_bytes/write_bytes. These short samples show no busy-loop penalty; they are not a long-duration ARM64 energy measurement. Active CPU includes native work and the benchmark's unchanged 2 ms inspection polling, which naturally issues more requests during slower runs. Do not attribute that whole CPU difference to the queue implementation. No precise per-query SQLite transaction or physical write attribution is claimed.

The separate production-binary activity comparison measured Managed Inference 25.1 ms, Custom Inference 54.3/56.0/62.3 ms for 1/4/16 messages, and one-request Custom Agent 54.2 ms (warm medians). Sample RSS medians were about 158–166 MiB in process observations; inspect raw KiB values for exact figures. The previous approximately 490 ms gap is now approximately 29 ms for a small Context. Native background execution still has additional work and stronger concurrency/cancellation behavior; these paths are not semantically interchangeable.

An inference-based Context manager before each of ten parent requests recorded **20 accounted model requests**, versus ten with the deterministic identity manager. Its warm example was about 1.3 seconds at zero throttle. Accounting includes the child expenditure; replacement is not presented as free or inherently more effective. Exact-baseline uninstrumented loops reproduced approximately 0.51/2.59/5.20/10.49 seconds for 1/5/10/20 requests. This supports the source-level causal conclusion independently of the instrumented worker fixture.

The workload coverage includes controlled immediate responses, callable tools, identity replacement, inference-based replacement and concurrent independent executions. Registered-tool approvals, parallel branches, cancellation, hard termination and native persistence integrity remain correctness qualifications rather than separate latency claims. Per-operation managed allocation, energy use, physical SQLite write volume and long-duration ARM64 behavior are not independently established by these samples. No performance claim is made for remote-provider quality or token savings.

## Compatibility and remaining decisions

No public type, workflow alias, memory format or persistence schema changes are introduced. No development-state reset is required by this refinement. Context byte/count ceilings remain unchanged; larger deployment capacity and broader multimodal/provider protocols are explicit follow-up decisions. Empty Context data remains legal, but attempting to infer from it now fails before dispatch. Native child faults previously surfaced as recoverable tool/transformation values now terminate the parent through the native fault boundary; this is an intentional correction, not a new application outcome.

Managed Agent remains on the qualified ChatClientAgent implementation. The existing Harness probe and documented mixed-call handoff limitation are unchanged. No Context policies, reference agent workflow, alternate scheduler, additional completion queue or value store were introduced.

Native ARM64 server execution was not performed in this round. Cross-publishing ARM64 packages and running ARM64 Go client tests do not satisfy that deployment qualification.

A larger capacity round should explicitly decide (rather than silently inherit): the deployment Context byte/field/count ceiling; protocol-envelope headroom for the largest admitted typed input; per-provider serialized-request and token ceilings; an explicit pre-deserialization provider response-byte bound; and independent evidence capture bounds. Publication, callable admission, restoration and public capability discovery must consume the same admitted capacity policy. Reducing a deployment limit must have defined behavior for already-admitted durable executions. This involves more than changing `MaximumBytes`: the shared String/schema compiler and public transport limits also need coordinated qualification. It is deferred for review, with current bounded defaults retained.

## Qualification status

The complete local qualification driver passed twice; the final run includes the expanded-schema budget correction. It passed 218 .NET tests, all runtime suites, native module discovery, package builds, installers and user-systemd checks. Six JavaScript tests and ordinary Go tests passed locally. Hosted x64 and ARM64 Go/web jobs, including race-enabled Go tests, passed. All hosted jobs passed against `a131da1d16d2e940eaf70aaa0d4a51d8aaeb8b95`: complete server qualification, x64/ARM64 Go and JavaScript qualification, and packaged Chromium journeys (ordinary authoring, functional execution, registered tools, independent modules and TLS gateway). [Qualification run 48911303539](https://github.com/Xin-Software/xin-agent/actions/runs/48911303539). The release job was intentionally skipped on `dev`. Local Go race execution was unavailable because this host has no C compiler; no local race-test success is claimed.

Focused coverage includes nested/duplicate logical JSON and provider metadata, missing/invalid fields, empty versus request-ready Context, outstanding call/result relationships, native Context-manager/Agent/Dispatch child faults, no provider request when the expanded response schema exceeds budget, authoritative Context replacement across restart, repeated approvals, uncertainty without redispatch, duplicate queued completion after hard termination, native instance lock contention, cancellation, strict Join/Race, evidence-disabled execution and fail-closed native persistence. Mandatory receipts and native commit boundaries remain unchanged.
