# Functional input and run-value storage review

Historical report for the checkpoint baseline at `f6f3db2`. Its functional semantics remain current; its aggregate checkpoint and parsed cache have been removed from production. See [native memory implementation](native-memory-implementation.md) for the authoritative architecture.

This round refines the architecture introduced at `248584e8e46a5220f2ee1149f688633132f3b8bd`. Elsa 3.11.0, .NET 11.0.101, native token scheduling, public successful contracts and durable operational envelopes are retained. No Context type or inference-loop change is included.

## Correctness changes

Operational combination now selects **Failure, then Cancelled, then success**. Equal-case ties use ordinal stable input IDs. All unsuccessful source contributions retain their original evidence. Race remains first-settled-completion selection; its persisted winner is not recomputed using this policy. Native faults and uncertain external effects retain their existing lifecycle.

Common preflight no longer returns immediately on an unsuccessful execution continuation. It inspects both continuations and available binding sources before evaluating successful expressions. The inspection traverses object/array construction, templates and conversion sources without executing conversions or constructing values. Property inspection preserves upstream operational cases rather than trying to access their properties. Missing sources on a bypassed path are not errors. With no unsuccessful contribution, ordinary resolution still enforces required availability and validation.

Coalesce's fallback is inspected only when an available successful parent selects it. An absent parent does not manufacture a fallback; an operational parent propagates unchanged. Recovery expressions are evaluated only in explicitly configured recovery mode. Dynamically selected tools contribute only their own trusted arguments; an unavailable/unsuccessful selector cannot activate other configured tools. Successful selector errors may be bypassed when an operational contribution already prevents normal execution.

`WorkflowRow.Bindings()` centralises conservative publication discovery for `Value`, `Right`, `RecoveryInput`, inference settings, per-tool arguments and implicit human templates. Concurrent variable analysis now includes recovery expressions. Static discovery deliberately includes all possible selected tools and fallbacks; runtime evaluation remains lazy. Other JSON configuration fields and Choice option values are static values, not bindings.

## Current storage costs

`WorkflowValues` retains one `Xin:Values` checkpoint in native workflow properties. Output values are keyed by activity identity, with outcome and continuation metadata. Loop bodies use separate child invocation scopes; this change does not invent an iteration identity or retain an extra value history.

Before optimisation, each `State` call deserialised the entire checkpoint. A common ordinary visit called it through `Read` (successful string view), `Inputs`/`ReadOperational`, `Continuations`, and output completion: at least four complete parses; old successful preflight also read continuations again. Recovery, Race, background re-entry and variable assignment have different counts. These counts are code-path observations, not production profiling counters.

`ReadOperational` still constructs an overlay dictionary for admission/session data, output aliases and operational cases. `Read` constructs another dictionary and calls `GetRawText` on successful values. Successful preflight, configuration and substantive operation can resolve the same value again. Neither the new cache nor the benchmark claims to remove these costs.

Every output/assignment still serialises the complete checkpoint. A small update processes unrelated large values. Elsa's state extractor retains the workflow properties dictionary, and its JSON state serializer serialises the checkpoint string as part of the full native state, escaping its JSON again. SQLite physically stores the full workflow state. This is not incremental payload persistence.

## Implemented optimisation

A single parsed snapshot is retained in native `WorkflowExecutionContext.TransientProperties`. It is reused only when its serialized source is the identical string currently held by the authoritative workflow property. Replacing or restoring that property invalidates the view. A new execution context can reconstruct it entirely from persisted state.

Writes shallow-copy checkpoint dictionaries, serialize the proposed snapshot, then replace the authoritative property and its parsed view. Existing readers are not mutated; unsuccessful serialization leaves the prior checkpoint intact. Immutable `JsonElement` payloads are shared within the execution context. There is no deferred flush, dirty-state protocol, process-global cache, second database or new persistence hook. Transient memory contains at most the current parsed snapshot per live workflow context, plus views retained by current callers.

Native workflow-instance locking serializes resume mutations before loading state. Background operations continue to deliver durable receipts and resume native execution; they do not write this cache or detached copies of workflow values. The optimisation does not claim thread safety for arbitrary concurrent mutation of an Elsa context.

## Alternatives

| Alternative | Native facilities and approach | Evidence and trade-off | Decision |
|---|---|---|---|
| Original checkpoint | Workflow properties, full parse on every read, full serialize on write | Existing durable behaviour; repeated parsing grows with retained payload size | Valid baseline, unnecessarily expensive repeated reads |
| Parsed write-through view | Native transient properties; unchanged persisted string | Controlled Release allocation/time comparison; unchanged persistence format, small implementation | Implemented |
| JSON element property | Store the discriminated checkpoint as structured JSON in native properties | Installed Elsa serializer round-trip and serialization probe; avoids string escaping, but still serializes the complete state | Promising follow-up; no production representation change in this round |
| Native variables/memory/typed ports | Individual union values through memory references and workflow-instance storage driver | Source review: workflow-instance driver converts writes to JSON nodes and reads back to declared types; native state still contains the variable dictionary. Requires presence, aliases, lifetime and output-index projection qualification | No measured end-to-end advantage established; defer redesign |
| Per-value workflow properties | Separate serialized envelopes plus metadata | Could reduce Xin's write amplification, but Elsa still persists the whole state; more keys and indexing rules | Not implemented or benchmarked; review alongside structured property if large-value workloads justify it |
| Deferred serialization | Mutable native/transient checkpoint flushed at persistence boundary | Requires all extraction, bookmark, background and failure paths to agree on flush ordering | Rejected for this round: complexity exceeds demonstrated need |

The native source review used Elsa tree `7383ba9312889e89f39bd2d14ef688f9434d6f11`; actual serialization probes use the installed 3.11.0 packages. Relevant native implementation: `WorkflowExecutionContext.TransientProperties`, `WorkflowStateExtractor.ExtractProperties`, `JsonWorkflowStateSerializer`, `WorkflowInstanceStorageDriver`. Native output registers alone are transient and are not a replacement for durable value ownership. Native memory declaration alone does not distinguish an unassigned value from explicit null; operational envelopes and presence handling remain necessary.

## Measurement method and limitations

`WorkflowValueStorageTests` provides opt-in Release probes via `XIN_VALUE_BENCHMARK` and `XIN_NATIVE_VALUE_BENCHMARK`. The paired checkpoint runs use the same host, workload, SDK, Release configuration and `DOTNET_TieredCompilation=0`; five samples of ten operations after warmup, forced GC before each sample. Baseline uses the original checkpoint implementation; candidate uses the parsed view. Test visibility is the only baseline source adjustment. Five reads model repeated resolution; this is **not** a complete activity benchmark. Restore mode clears native transient state before each group of five reads. Small-update mode overwrites one small value among retained larger values.

The probes record per-thread allocation, collection counts, managed heap snapshots and process RSS. Heap/RSS are process-wide observations, not isolated retained payload sizes. Forced-GC microbenchmarks do not predict production throughput. The 512-entry probe exceeds current public graph limits deliberately to examine storage mechanics. Payloads model structured messages without introducing a public Context type.

`tests/workflow_storage_benchmark.py` measures admitted sequential and parallel workflows on the Release service without inference or tools. It records native checkpoint/state bytes, cumulative SQLite files including WAL, process RSS/high-water memory, API duration including polling, and execution-trace span excluding polling. Four invocations per fresh configuration include one labelled warmup. Database growth includes execution evidence and native history; it is not attributed solely to value storage. Large fixture rejection is recorded rather than bypassing admission limits.

Repeated callable-iteration history growth is not separately benchmarked here. Existing structured-loop, child receipt and restart qualification covers correctness, not a performance claim. No native ARM64 performance measurements or statistical significance claims are made.

## Qualification

Final implementation candidate: `17fdd8b6cda8f2cad19669b1b628c5a4b0c9f0f0`. The documentation-only completion record follows that commit; no implementation changes were made after its qualification.

| Qualification | Result |
|---|---|
| Complete local `./scripts/qualify.sh` | Passed, exit 0; locked restore, Debug/Release builds, 156 .NET tests, native persistence/Agent Framework probes, service and workflow suites, tools, modules, administration, formatting, four server archives, x64 installer and native user-systemd sandbox |
| Native Elsa port investigation | 361 checks passed across 41 scenarios per execution mode/order and separate processes; counter mode remains a comparison fixture only |
| Forced concurrent-resume regression | Fails with original native local client; passes with native instance locking and rejects duplicate right-branch execution/cancellation signals |
| Additional queued-receipt stress | 20 fresh-state hard-kill/restart trials passed with no duplicate right-branch execution |
| Local independent client | Go tests and all six JavaScript graph tests passed |
| Hosted framework, web and browser | [Run 48813876555](https://github.com/Xin-Software/xin-agent/actions/runs/48813876555) passed on the implementation candidate; server qualification, x64/ARM64 web builds/tests/installers and packaged Chromium journeys all green |

The focused host coverage includes Failure/Cancelled combination, explicit recovery, exclusive Merge followed by strict Join, mixed continuation/data evidence, suspended-state restart, callable/Agent delivery and cooperative background cancellation. Cache tests cover case identity, transient-state loss, authoritative-property replacement, read-snapshot isolation and rejected-write atomicity. The initial Merge fixture omitted a required operational continuation and was correctly rejected; the corrected fixture passes. Initial hosted run 48811018629 failed on the concurrent-resume defect described below; the final green run includes the fix.

Native ARM64 **server execution** remains unqualified: its archives were cross-published. Hosted ARM64 **web** tests ran natively, including Go's race detector and installer checks. Browser qualification ran on hosted x64. These are distinct claims. No merge or release was performed.

Compatibility: public successful schemas and persisted operational envelope/checkpoint versions are unchanged. This round requires no development data reset or migration. Failure-first combination is the deliberately changed policy; previously selected Race winners remain stable.

### Measured results

Raw samples and machine/runtime metadata: [functional-refinement-x64.json](benchmarks/functional-refinement-x64.json). Medians below are isolated checkpoint operations, with five reads per read/restore operation:

| Retained entries / payload each | Operation | Original ms | Parsed view ms | Original allocated bytes | Parsed view allocated bytes |
|---|---|---:|---:|---:|---:|
| 16 / 64 B | Five repeated reads | 0.436 | 0.001 | 116,336 | 16 |
| 512 / 64 B | Five repeated reads | 13.760 | 0.001 | 3,801,456 | 16 |
| 512 / 8 KiB | Five repeated reads | 25.710 | 0.001 | 24,609,136 | 16 |
| 512 / 8 KiB | Small update | 8.914 | 3.987 | 13,402,632 | 8,518,760 |
| 512 / 8 KiB | Restore + five reads | 25.923 | 5.349 | 24,567,376 | 4,913,520 |

The repeated-read reduction is substantial and attributable to removing repeated parsing. The residual large-update allocation demonstrates that whole-checkpoint serialization remains significant. A new turn still pays for its first parse. Live memory may increase because one parsed snapshot remains reachable through the context; allocation reductions must not be presented as an equal reduction in retained memory.

The installed native state serializer probe (128 payloads of 8 KiB) measured median 7.077 ms for a string property versus 2.688 ms for a JSON-element property. Persisted bytes were 1,069,273 versus 1,058,991, with approximately 2.40 MB versus 2.36 MB allocated per serialization. This measures one serialization stage and a serializer round-trip, not durable host recovery, native variable access or a complete alternate storage implementation. It supports further investigation of structured properties, not an automatic production cutover.

End-to-end trace medians were 98.84→96.33 ms for eight sequential 64-byte payload activities and 112.05→104.87 ms for 4 KiB payloads. Parallel 4 KiB cases measured 72.58→66.61 ms (two branches), 83.64→85.04 ms (four), and 119.14→116.25 ms (eight). These small unpaired samples are noisy; no general throughput improvement is claimed. Native scheduling, evidence and SQLite dominate these admitted small workflows. Final host samples include both the parsed view and native instance locking; they do not isolate the cost of either change. The host fixture uses default runtime tiering, unlike the checkpoint microbenchmark. Final candidate measurements were run in isolation; earlier samples overlapping other test/format work were superseded rather than used for comparison.

For eight sequential activities, final checkpoint size was 1,502 bytes at 64-byte payloads and 41,822 bytes at 4 KiB payloads. SQLite files after four invocations totalled approximately 5.2 MB and 5.7 MB respectively, including WAL and evidence. Public fixture limits prevented 32-activity publication (`definition_too_large`) and 128-activity drafts (`invalid_draft`; draft limit 64 rows/32,000 JSON bytes). An initial 8 KiB input also exceeded the wrapped admission input limit; host measurements use 4 KiB. These limits remain unchanged. Larger storage probes bypass authoring only for isolated internal measurement, not execution admission.

Recommendation: retain the simple parsed write-through view. Before introducing much larger working Context values, investigate a structured or per-value native property representation, measure successful-view copying, and reconsider public payload/definition limits deliberately. Do not promise that the current full-checkpoint write path is incremental or suitable for unrestricted large context histories.


### Concurrent resume defect found during qualification

Hosted run [48811018629](https://github.com/Xin-Software/xin-agent/actions/runs/48811018629) and a local complete run timed out after a hard process kill with a durable queued background receipt. Retained SQLite state showed that the receipt had been consumed and the left operation had completed, but the persisted workflow still contained its old background bookmark and only the right branch's values. The native local client allowed two resumes to load the same instance and overwrite each other's state. This affects native tokens and bookmarks as well as Xin values; parsing the checkpoint again cannot repair it.

A qualification-only barrier now pauses native background completion before its commit while an independent human response is submitted. With the original local client, the test reproduced duplicate right-branch execution and duplicate cancellation signals. The new assertions reject both duplicates even if the workflow eventually finishes. This is a concrete concurrency constraint, not a speculative cache-coherency requirement.

The server now selects Elsa's existing `DistributedRuntimeFeature` from `Elsa.Workflows.Runtime.Distributed` **3.11.0**. Despite its name, this is used on the existing single-host SQLite server with Elsa's file lock provider, explicitly acknowledged as local-only. Its native client acquires the workflow-instance lock before loading and resuming the instance. No cluster, external service, custom scheduler, distributed cache or new value database is introduced. Added dependency lock entries belong to this same-version native feature and its resilience dependencies; existing package versions are unchanged. Native lock-acquisition resilience does not retry substantive workflow operations.

The paused-resume regression fails with the original client and passes with instance locking. Twenty additional fresh-state hard-kill/queued-receipt trials passed with no duplicate right-branch execution. Native cancellation, side-effect uncertainty and receipt recovery remain subject to the complete qualification suite. This correction also establishes the concurrency assumption required by the parsed snapshot optimisation.

## Subsequent native memory investigation

The parsed-checkpoint implementation remains the production baseline. The
[native memory investigation](native-memory-investigation.md) evaluates replacing
it with native scoped variables, documents actual receipt serialization limits,
and supplies paired Release measurements and a hard-kill SQLite prototype.
Its recommendation is subject to review and is not a completed production cutover.
