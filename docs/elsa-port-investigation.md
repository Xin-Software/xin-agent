# Elsa 3.11.0 port and scheduling investigation

Investigation begun on 10–11 December 2026 against Xin revision `742cafe` for [the revised workflow port design](workflow-port-design.md), then extended through the functional implementation. Earlier sections are chronological experimental findings. The final integration section records current production decisions and their qualification; superseded recommendations are not competing architectures.

## Original version and configuration

The original investigation used Elsa 3.11.0 on .NET 10. The framework upgrade retains Elsa 3.11.0 and targets .NET 11. The installed package XML and upstream tag `3.11.0`, commit `7383ba9312889e89f39bd2d14ef688f9434d6f11`, were inspected. Experiments execute the installed NuGet binaries. Upstream source was checked out separately under `/tmp` for inspection.

[HostApplication.cs](../src/Xin.Agent.Hosting/HostApplication.cs) configures FlowchartFeature without selecting an execution mode. No application source sets the token flag or overrides the workflow execution-mode property. Elsa's DI options default to CounterBased and its static UseTokenFlow flag defaults to false. The original generated Xin flowcharts therefore used counter-based execution under the checked configuration. This conclusion combines configuration/source inspection and the probe's observed package defaults; the investigation did not instrument a deployed Xin server.

Elsa selects mode from workflow execution properties first, DI options second, and the static fallback last. FlowJoin.ExecuteAsync separately checks the static flag for ancestor cancellation. The probes deliberately left that flag false while selecting each mode through DI, matching a plausible application configuration. A future mode selection must review this mixed configuration behaviour and persist its intended semantics. [Flowchart source](https://github.com/elsa-workflows/elsa-core/blob/7383ba9312889e89f39bd2d14ef688f9434d6f11/core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Activities/Flowchart.cs), [options](https://github.com/elsa-workflows/elsa-core/blob/7383ba9312889e89f39bd2d14ef688f9434d6f11/core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Options/FlowchartOptions.cs), [FlowJoin](https://github.com/elsa-workflows/elsa-core/blob/7383ba9312889e89f39bd2d14ef688f9434d6f11/core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Activities/FlowJoin.cs).

## Revised recommendation

The 11 December extension evaluates the proposed explicit constructs, rather than compatibility with WaitAllActive. Recommend token-based execution for the new structured port model, with authoring Merge projected to native Cascade metadata, Join to native Merge metadata, with Race now gated on explicit-subscription cancellation qualification. The later cancellation decision below withdraws the direct native Race mapping. Publication must validate the corresponding regions and exclusivity guarantees. This supersedes the initial counter-mode recommendation below; production configuration had not changed at that investigation stage; the later implementation uses token mode exclusively.

The absence of WaitAllActive equivalence is expected for a strict Join receiving an unselected path. Such a graph should be rejected. Conditional parallelism should converge its alternatives through authoring Merge before reaching Join.

## Counter and token semantics

Counter mode uses connection visitation/following state. Ordinary implicit joins use WaitAllActive. Explicit FlowJoin supports WaitAll, WaitAllActive and WaitAny; its default is WaitAny. WaitAll requires every inbound contribution to be followed. WaitAllActive allows skipped branches after their execution decisions are established. WaitAny schedules on an arriving branch and cancels remaining inbound work. [Counter implementation](https://github.com/elsa-workflows/elsa-core/blob/7383ba9312889e89f39bd2d14ef688f9434d6f11/core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Activities/Flowchart.Counters.cs).

Token mode has Merge, Converge, Stream, Cascade and Race metadata on activities. Merge requires tokens on all forward inbound connections; Converge also includes backward connections. Race schedules a winner and cancels inbound competitors. Stream uses an opportunistic upstream-token check. Cascade uses arrival/blocking logic; its precise repeat-activation behaviour needs dedicated qualification before exposure. Upstream descriptive comments alone are insufficient to define the user contract. [Token implementation](https://github.com/elsa-workflows/elsa-core/blob/7383ba9312889e89f39bd2d14ef688f9434d6f11/core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Activities/Flowchart.Tokens.cs).

FlowJoin is adapted to token metadata by mapping WaitAny to Race and both other modes to Merge. Consequently, token WaitAllActive does not have the counter mode's treatment of skipped paths. This difference was reproduced in the installed binaries. The initial matrix covered FlowJoin and implicit merges. The extension below also executes all five direct custom-property modes in nested, repeated and concurrent graphs. [Mapping implementation](https://github.com/elsa-workflows/elsa-core/blob/7383ba9312889e89f39bd2d14ef688f9434d6f11/core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Extensions/ActivityExtensions.cs).

## Initial executed experiments

The isolated [ElsaPorts harness](../tests/qualification/ElsaPorts) uses Elsa runtime, management, native Event bookmarks and Dapper/SQLite. Small Observe activities record activation counts, expose two native inputs/outputs, emit selected execution outcomes and inject a deliberate fault. Native scheduling decides activation. No Xin dependency scheduler or block-value ledger participates.

For each mode the runner starts 19 workflows and invokes four additional processes, each resuming at most one bookmark per workflow. This creates real host teardown/restart and database reload between branch completions and loop iterations. It resumes the alphabetically first bookmark, so alternative completion orders remain untested. Faulted workflows are inspected without attempting recovery.

The executed runner reported **58 passing assertions**, covering 38 scenario/mode combinations and 190 recorded state snapshots. These assertions include undesirable native outcomes to document their behaviour. Passing this probe does not mean every scenario is safe for Xin authors. Raw observations and databases are retained in the temporary directory printed by the runner.

| Scenario | CounterBased observation | TokenBased observation |
|---|---|---|
| Two Event branches, WaitAll | Both suspend; first resume leaves the other bookmark; second resume runs downstream once. | Same observed result. |
| Two Event branches, WaitAllActive | Same synchronisation and durable restart behaviour. | Same while both branches are activated. |
| Two Event branches, implicit join | Same synchronisation in this graph. | Same in this graph; no general guarantee about arbitrary implicit merges is inferred. |
| Two Event branches, WaitAny | First resume completes downstream once and removes the losing bookmark. | Same observed cancellation of the losing wait. |
| Mutually exclusive outcomes, WaitAll | Workflow finishes without running downstream observer. | Workflow remains suspended with no bookmark and no downstream observer. |
| Mutually exclusive outcomes, WaitAllActive | Selected branch runs downstream once. | Suspended with no bookmark, like WaitAll. |
| Mutually exclusive outcomes, WaitAny or implicit | Selected branch runs downstream once. | Same in this graph. |
| One waiting branch and one throwing branch, all four joins | Faulted; downstream observer never runs; waiting bookmark remains recorded. | Same observed result. |
| Two-iteration flowchart backedge with parallel waits | WaitAll, WaitAllActive and implicit joins finish after four resumes, with two downstream visits. WaitAny completes two iterations with fewer resumes. | Same for the exercised graph. |
| Native For containing Sequence and Parallel | Two iterations, two waits per iteration, persisted integer carried from 0 to 1 before the second increment; final observer runs once after four restarts. | Same; this structured container behaviour does not depend on flowchart merge mode. |
| Two native inputs/outputs through workflow variables and a wait | Integer 42 and String `[1,2]` reach the consumer after restart with their logical types preserved. | Same. |
| Alternative skips producer before a consumer | Consumer sees default integer 0 and null text through native variable reads. | Same. |

The Event waits exercise the native suspension mechanism used to build human interactions. They do not exercise Xin's question presentation, operator ownership, confirmation receipts or expiry. The restart test is orderly process shutdown after persisted suspension, not process termination during an in-flight storage write or external operation.

## Native value management findings

The probe's Observe activity declares Input<int>, Input<string?>, Output<int> and Output<string?>. Its output memory references feed declared variables, and downstream inputs use native Variable expressions. Explicit WorkflowStorageDriver configuration preserved values across restart. An initial fixture without that driver read defaults after restart; the final reproducible fixture includes the driver.

Get on a null String input throws a required-input exception; GetOrDefault permits it. Nullable CLR annotations alone do not change that access behaviour. An uninitialised Int32 variable read as 0. Therefore Xin must retain strict presence validation in addition to native types. A presence-aware adapter or native memory-presence inspection may be necessary, but it should not control scheduling.

Native storage can plausibly replace authoritative run-scoped block values and routed-input slots. This investigation establishes primitive persistence through variables, not complete parity for arbitrary ValueSchema objects, absence, child results, direct output expressions or session state. Native variable lifetime must be chosen explicitly. Cross-run session storage, authority and durable side-effect receipts have separate purposes and should be retained until an equivalent qualified mechanism exists.

## Explicit-construct extension executed on 11 December

The harness now adds 20 scenarios to the original 19, and executes each in counter and token mode with both ascending and descending bookmark-resume order. Each combination starts the workflows and performs six resumes in separate processes. The successful run reported **333 Python assertions**, **39 scenarios × 2 modes × 2 orders**, and **1,092 state snapshots across 28 processes**. Production resource-scope storage checks also run in each process and throw on mismatch. All passed. Temporary run evidence was retained at `/tmp/xin-elsa-ports-olv7pyuu`; a fresh run prints its own location.

Native FlowFork activates tests, conditional security review and an unrelated waiting branch. Nested native FlowDecision activities select review or skip paths. The alternative convergence activity carries each candidate native merge mode. Its result and the tests branch feed a strict native Merge-metadata join. The observer following that join must execute once and only after both required paths finish. Unrelated execution must also complete once.

A separate native For repeats a Flowchart body twice, with an observer selecting opposite outcomes on successive iterations. Each iteration contains parallel waits, alternative convergence and a strict join. Recorded native execution-context IDs confirm distinct iteration-end activations. This establishes token/control isolation in the tested structured region; arbitrary cross-iteration data references remain outside the claim.

A concurrent-input graph deliberately supplies both inputs to each candidate merge mode. It distinguishes alternative convergence from strict joining and racing. The runner asserts these observed behaviours, including outcomes that publication must reject for a given authoring construct.

| Native metadata | Token-mode observations | Suitability for proposed authoring |
|---|---|---|
| Cascade | Nested exclusive alternatives converge once, unrelated waits survive, and alternating loop paths complete twice with distinct native identities. Two actual concurrent arrivals produce two downstream visits in the gated probe. | Recommended authoring Merge, with publication proof of mutual exclusivity. |
| Merge | Both parallel contributions synchronise once across restart. Mutually exclusive contributors leave the activity unresolved. | Recommended strict Join. Reject direct conditional alternatives. |
| Converge | Same as Merge for the tested forward-only joins. Source also requires backward connections. | No author-facing requirement established; keep unexposed initially. |
| Race | First competitor runs downstream once and removes the competing bookmark, while the unrelated branch still completes. Repeated structured-loop cases complete. | Native behaviour only. Not the proposed authoring Race: ancestry-selected cancellation conflicts with explicit subscriptions. |
| Stream | Tested exclusive convergence and strict downstream joins complete, with unrelated branches preserved. Concurrent gated arrivals yield one downstream visit in this fixture. | Not selected as authoring Merge because it uses opportunistic upstream-token logic. |

Counter mode completed the same custom-metadata scenarios using its implicit WaitAllActive rules. It ignored Stream/Cascade/Merge/Converge/Race metadata: even concurrent Cascade and Race nodes behaved as ordinary counter joins. Counter mode can implement strict Join and Race through FlowJoin, but cannot reuse the token projection unchanged.

For Merge, metadata on an ordinary native-completing activity is sufficient at runtime; the probe uses Observe for visibility. Recommend an explicit authoring Merge node with that metadata so intent is inspectable and the validator can distinguish it from Join. No new scheduling implementation is required.

### Resource-scope experiment

[ScopeProbe.cs](../tests/qualification/ElsaPorts/ScopeProbe.cs) calls the actual Xin RunStore.RouteInput implementation and inspects its persisted SQLite scope rows. It verifies branch-scope intersection at a join, selected-path scope at an alternative merge, further restriction by edge grants and persistence across process restarts. The probe does not reimplement the intersection algorithm.

It also confirms a limitation. A target first receiving `{common, tests}` and later `{common, review}` retains only `{common}` because resource_scopes is keyed by run and static activity. That is appropriate for concurrent contributions to one join activation, but can over-restrict a later independent activation. The design must use native execution occurrences and contribution provenance for governance bookkeeping. It must not invent a new scheduler. Full token-to-Xin authority integration and DemandResource enforcement through the future projected activities remain unqualified.

### Callable Inference source review

Current WorkflowData validation rejects a callable output that is not assignable to the activity's single response contract. CallableModelActivity.ResumeTools decodes the child value, validates it as an Inference response and follows `done`. These checks need replacement by per-assignment/per-outcome validation and routing. The existing typed single-call guard is retained. Agent currently returns decoded logical values through FunctionResultContent with preserved call IDs; the proposed boundary additionally includes the stable terminal outcome ID.

This is source-confirmed implementation work, not executed qualification of the new callable port model. [WorkflowData.cs](../src/Xin.Agent.Core/WorkflowData.cs), [CallableModelActivity.cs](../src/Xin.Agent.AI.Module/CallableModelActivity.cs).

## Conclusions for the design

- Keep all execution activation, synchronisation, loops and bookmarks under Elsa. No additional Xin runtime dependency scheduler was justified by the exercised requirements.
- The initial recommendation favoured counter mode for active-path joins. The explicit-construct extension supersedes that recommendation with token mode and publication-enforced Merge/Join distinctions.
- Expose explicit scheduling activities and separate data bindings from execution connections. Reject missing synchronisation and ambiguous scalar sources during publication.
- Add strict input-presence and terminal-outcome validation. Native default values and Finished status do not establish those Xin guarantees.
- Use native workflow values where qualified and keep evidence/authority/session responsibilities distinct. Avoid creating duplicate mutable run state.

## Remaining qualification before architecture commitment

| Requirement | Evidence so far | Remaining work |
|---|---|---|
| Parallel and joins | Native counter/token matrix with durable waits. | Product catalogue projection, more complex nesting and static-flag configuration variants. The extension verifies native FlowFork, nested conditions and both completion orders. |
| Optional values on alternatives | Skipped branch and uninitialised native reads observed. | Xin presence representation, null versus absent, explicit fallback and required-input rejection. |
| Human interaction in parallel | Native Event bookmarks survive restart. | Actual Xin confirmation, ownership, expiry, cancellation and Agent/child resumption. |
| Join recovery | Separate processes reload SQLite after each suspension. | Hard crashes, transactional delivery, duplicate external events and recovery during effects. |
| Loops and parallel work | Native For/Parallel and a simple flowchart backedge, carried integer. | Deeply nested loops, scoped data references, parallel variable conflicts and irregular cycles. The extension verifies fresh Flowchart bodies inside For and alternating paths across iterations. |
| Multiple native ports | Two primitive inputs and outputs through durable variables. | DTOs, arrays, nullable values, direct output expressions and generic public schema adaptation. |
| Failures and cancellation | Throwing branch and WaitAny cancellation of competing waits. | Explicit whole-run cancellation, cancelled structured Parallel branches, fault recovery and uncertain external operations. |
| Exactly one workflow outcome | Counter WaitAll can finish without downstream visit. | Native Return projection, multiple terminal branches, outstanding work and boundary enforcement. |

No full product qualification, browser qualification or performance benchmark was run for this investigation. No production code was changed. Builds succeeded with NU1900 warnings because the sandbox could not write NuGet's vulnerability-cache file; vulnerability metadata refresh was therefore not verified.

## Explicit cancellation and presence follow-up

The settled design adds cancellation subscriptions as a third relationship alongside execution and data. It also settles Input/Return, deterministic construction, Failure and lexical value/resource scopes. These public semantics are no longer open questions. Native projection and end-to-end recovery remain qualification work.

### Executed targeted cancellation

The harness adds `targeted-cancel`: a native fork starts a signalling wait, a target wait and an unrelated wait. After restarting, the signal branch finds the live target execution context and invokes native `CancelActivityAsync` twice. It then starts a later wait. Both counter and token modes and both resume orders are exercised. Forward order establishes cancellation of a live target; reverse order also exercises the case where that target already completed.

The expanded suite reports **345 passing Python assertions**, 40 scenarios × 2 modes × 2 orders, 1,120 snapshots across 28 processes. The unchanged production scope checks and the new native memory assertions run in each process in addition to the Python count. Final run evidence: `/tmp/xin-elsa-ports-bj7zhgoo`, with build/test log `/tmp/xin-elsa-cancellation-final.log`. The assertions include limitations, not just desirable behaviour.

Verified in the live-target case:

- The target context transitions to Canceled and its bookmark disappears.
- Duplicate cancellation does not fault the workflow.
- The unrelated wait and later wait remain. Their completion lets the workflow finish.
- The target bookmark remains absent on the next process restart.
- The cancelled target's `CancellationToken.IsCancellationRequested` is **false**. Context cancellation does not itself supply the linked runtime token required by the proposed abstraction.

The fixture explicitly selects a target for investigation. It does not implement durable subscriptions, a source latch, a scheduler or a production cancellation service. A later wait still starting demonstrates why cancelling existing contexts alone cannot enforce signal-before-subscription semantics. No tools, providers or separately admitted child workflows were cancelled by this fixture.

### Native source findings

`ActivityExecutionContextExtensions.CancelActivityAsync` checks terminal state, withdraws scheduled work belonging to the context, cancels descendants, clears bookmarks/callbacks, transitions status, sends CancelSignal and publishes ActivityCancelled. This provides a native target-operation primitive. Scheduled work withdrawal is source-confirmed here, not separately qualified by the new suspended-wait scenario. Bookmark removal also uses ActivityNodeId, so simultaneous same-definition occurrences require explicit isolation testing before relying on it for arbitrary nested subscriptions.

`WorkflowExecutionContext.Cancel` signals workflow-level token sources. It is not a selectively scoped cancellation source for arbitrary subscribed activities. The inspected APIs do not provide the proposed durable named-source registry, linked subscription membership or future-activation latch. Native context properties and workflow storage are candidates for persisting a small Xin capability adapter; serialising a CLR CancellationToken is not an option.

Sources at the inspected commit: [context cancellation extension](https://github.com/elsa-workflows/elsa-core/blob/7383ba9312889e89f39bd2d14ef688f9434d6f11/core/src/modules/Elsa.Workflows.Core/Extensions/ActivityExecutionContextExtensions.cs), [context cancellation internals](https://github.com/elsa-workflows/elsa-core/blob/7383ba9312889e89f39bd2d14ef688f9434d6f11/core/src/modules/Elsa.Workflows.Core/Contexts/ActivityExecutionContext.Cancel.cs), [workflow cancellation](https://github.com/elsa-workflows/elsa-core/blob/7383ba9312889e89f39bd2d14ef688f9434d6f11/core/src/modules/Elsa.Workflows.Core/Contexts/WorkflowExecutionContext.Cancel.cs).

### Native memory presence

`PresenceProbe` exercises installed MemoryRegister and MemoryBlockReference APIs. Before declaration, HasBlock is false. After declaration without a value, HasBlock is true and Get returns null. After explicitly writing null, the same observable pair remains true/null. Zero, false and empty string retain their logical values when written. Thus declaration checks alone cannot distinguish uninitialised from explicitly null for predeclared native slots. This is separate from the earlier persisted variable/default experiment.

Source inspection agrees: MemoryBlock contains Value and Metadata but no built-in produced-value flag; MemoryRegister tests whether a block is declared. MemoryBlockReference.GetBlock can declare a missing block on read. Do not equate block existence after access with production. [MemoryRegister](https://github.com/elsa-workflows/elsa-core/blob/7383ba9312889e89f39bd2d14ef688f9434d6f11/core/src/modules/Elsa.Expressions/Models/MemoryRegister.cs), [MemoryBlockReference](https://github.com/elsa-workflows/elsa-core/blob/7383ba9312889e89f39bd2d14ef688f9434d6f11/core/src/modules/Elsa.Expressions/Models/MemoryBlockReference.cs).

Next evaluate controlled lazy slots or a small internal presence-aware value in native storage. The experiment does not choose the final representation or establish wrapper persistence. Neither approach should add scheduling or a second authoritative run-value database.

### What needs Xin integration, and qualification gates

| Requirement | Native support / limitation | Required next qualification |
|---|---|---|
| Explicit membership | Targeted context cancellation works; native Race selects ancestors instead. | Scoped source IDs and subscriptions, native context targeting, multiple sources, unrelated and same-node occurrences. Do not expose native Race unchanged. |
| Durable latch and late subscribers | No equivalent established in the inspected APIs. | Small native-state adapter, source creation at scope entry, persisted signal, activation guard, runtime token reconstruction and duplicate delivery. |
| Queued/running/suspended cancellation | Suspended target qualified; queued withdrawal source-confirmed. | Not-yet-started activities, active provider requests, background work, actual human question invalidation, expiry and response races. |
| Race winner and settlement | Native first-arrival machinery exists, but bundled ancestry cancellation conflicts with membership. | Winner receipt atomicity, native notifications/bookmark wait for explicit settlement, simultaneous results and all-cancelled/fault paths. Strict success Join alone is insufficient after cancellation. |
| Child invocation cancellation | Native context descendants differ from Xin separately admitted children. | Explicit parent-child authority, receipt correlation, original tool call ID, crash/restart and no duplicate side effect. |
| External settlement | A cancelled context is not proof an external effect stopped. | Existing intent/evidence accounting for requested/confirmed/interrupted/uncertain/completed states, Return guard and no automatic retry. |
| Presence | Declaration is not production; defaults and explicit null can be indistinguishable. | Native presence adapter across structured values, optional outputs, variables, loops, human/child results and restart. |
| Return | Native completion can cancel descendants. | Guard against live/uncertain work before completing, exactly-one terminal receipt and explicit prior settlement. No implicit cancellation/wait. |
| Lexical authority | Existing run/static-activity intersections over-accumulate. | Native occurrence and enclosing-scope authority integration, join intersections, loop reset without privilege restoration, dynamic resources and child grants. |

These requirements cannot be met merely by selecting an Elsa merge mode or passing an in-memory token. They justify narrowly scoped Xin contract/capability/settlement adapters if further native qualification confirms the gap. They do not justify a custom dependency scheduler. Token mode remains recommended for explicit Merge/Join; cancellation is a separate release gate. No unrestricted Race, hard-crash safety, external-effect cancellation or end-to-end new-model recovery is claimed here.

## Production adapter qualification: explicit acyclic scheduling

The fourth implementation increment now projects explicit acyclic workflows into the verified token modes. `FlowchartExecution` selects `TokenBased` through the installed package's `Flowchart.ExecutionModePropertyKey` on the workflow execution context. No static global flag is changed. Native activity metadata is pinned and checked when revisions load: authoring Merge uses `Cascade`, authoring Join uses `Merge`.

The real-host `tests/workflow_scheduling.py` suite verifies the persisted `Flowchart:ExecutionMode = TokenBased` property, strict joins in both human-response orders, process death after one contribution, the original remaining question after restart, exactly one Join/Return, nested parallelism, conditional convergence inside an unrelated parallel branch, resource narrowing/intersection, handled conversion failure and whole-run cancellation.

An additional experiment exposed an important difference from the old adapter: emitting an unconnected `unhandled` completion after a branch failure can leave a strict token Join suspended indefinitely. Explicit scheduling now propagates an unhandled failure into native fault handling. The qualification verifies a failed run, invalidated human requests and no Join/Return. Handled failures still converge through their declared recovery path. This is an execution adapter correction, not a scheduling algorithm.

This production scope excludes cycles, partial/overlapping joins not proven by structured region analysis, explicit cancellation subscriptions, Race and occurrence-scoped values. The earlier isolated native loop and cancellation probes remain evidence for further work, not qualification of those unimplemented Xin capabilities. Full packaging, external-provider cancellation, exhaustive crash boundaries and performance comparisons were not run for this increment.

## Implementation follow-up: background execution boundary

Further inspection of the installed Elsa 3.11.0 source confirms that `DefaultActivitySchedulerMiddleware` awaits each foreground work item. An ordinary Parallel therefore does not, on its own, let a sibling signal interrupt an activity that is awaiting a provider request.

Elsa provides `BackgroundActivityInvokerMiddleware`, `IBackgroundActivityScheduler` and `BackgroundActivityInvoker`. The native invoker loads a detached workflow checkpoint, invokes the activity and resumes its background bookmark with output, journal and activity properties. This is the relevant native integration candidate, not a reason to add a Xin scheduler. The Xin host currently installs the default foreground pipeline. Its suspended-run dispatcher recognises human and callable bookmarks; background bookmarks require an explicit integration review.

Source inspection is **not runtime qualification** of that integration. Before exposing Race or selective running-operation cancellation, qualify: activity re-entry on background resume; transfer of typed values into the owning checkpoint; cancellation of the native background job; invalidation of human/child receipts; no duplicate external dispatch; and uncertainty when cancellation races with completion. Native context cancellation alone still does not signal the context's in-memory CancellationToken, as the earlier probe demonstrated. No unrestricted Race or background switch has been exposed on the strength of source inspection alone.

The actual Xin host has now qualified presence-aware native workflow-property storage across a hard restart, including integer counter state, ordered arrays, joined branch values, named child outcomes and Agent resumption. These tests establish the current acyclic checkpoint behaviour, not loop-local lifetime or background-write merging.

## Implemented best-effort adapter qualification

The installed Elsa native While has been exercised through a structured Loop wrapper and an ordinary pinned child workflow per iteration. A private, non-authorable condition expression reads the wrapper's persisted continuation flag; Elsa schedules each body occurrence. Qualification restarts during the first human bookmark, publishes a changed body, then completes three iterations using the original revision. A second case puts Parallel, two human questions and strict Join inside each iteration. Both passed. Persisting the Loop configuration in native context properties is necessary because the original Settings input memory is not available at every child-resume callback.

Explicit cancellation uses `CancelActivityAsync` for selected native contexts, not native Race ancestor traversal. Native cancellation withdraws scheduled work and bookmarks but is not a durable .NET CancellationToken. The source latch and stable winner live in persisted workflow properties. Child cancellation and interaction closure reuse Xin's existing run/receipt/evidence mechanisms. Native cancellation does not emit the token required by strict Join; the publication validator rejects that combination.

Verified real-host cases include both independently typed Race winners, restart before winner selection, late interaction rejection, latch persistence, activation after a signal, unrelated work remaining active, and cancellation of a bookmarked callable child after parent restart. These tests do not establish pre-emptive interruption of external processes or provider requests. Best-effort semantics explicitly permit completion before a cancellation request can be processed. Uncertainty and resource accounting remain independent of cancellation.


## .NET 11 and cooperative cancellation investigation

The unchanged native probe passed 345 assertions on SDK 11.0.101 / C# 15: 40 scenarios in each execution mode and arrival order, seven separate processes per combination. This verifies the earlier scheduling observations on the new runtime, not functional operational-value propagation.

Source review of Elsa 3.11.0 `BackgroundActivityInvoker`, `BackgroundActivityInvokerMiddleware` and `LocalBackgroundActivityScheduler` confirms that background execution captures activity output/properties and enqueues native bookmark resumption. A cancelled job token suppresses both normal and fault resumption. Operation cancellation therefore needs a distinct runtime token. Background code must not concurrently mutate the foreground `Xin:Values` property; publish captured results during native foreground resumption.

The local scheduler uses `IJobQueue`. Durable scheduling and restart after dispatch require experiments with Xin's existing dispatcher and intent tracking. No new background integration or safe side-effect cancellation is claimed by this source review. Native path termination still does not supply a completion token to strict Join. Keep the current publication guard until cooperative completion is qualified.

The governing implementation direction is [intrinsic functional bindings](functional-bindings.md). Native activity cancellation is reserved for path termination, not ordinary author subscription semantics.


### Operational completion through strict Join

The extended probe passes 361 assertions over 41 scenarios per mode/order on .NET 11. The added scenario waits on both branches, publishes a discriminated Cancelled value on one branch, completes that activity normally, then uses strict native Merge metadata at Join. A downstream functional consumer runs once, bypasses its substantive operation and preserves the original evidence visit ID. Separate processes and both arrival orders confirm checkpoint recovery before/after the first contribution.

This establishes that Elsa need not interpret operational values to synchronise them. The event represents an already-settled operation; this does not qualify runtime cancellation tokens, live provider/tool interruption, child cancellation settlement or Race losers. The production cancellation/Join restriction remains until those integrations are demonstrated.

## Final functional integration findings (.NET 11)

This section supersedes the earlier implementation gates and adapter descriptions; those sections record the experiments that led to the current design, not alternative production architectures.

Production uses token flow exclusively. Authoring Merge maps to native Cascade, strict Join to native Merge. Ordinary cancellation subscriptions do **not** call native activity cancellation: occurrence-scoped operation tokens interrupt cooperative work, then the owner publishes Cancelled and completes normally. Native workflow cancellation remains termination. No scheduler, replacement completion tokens or graph traversal to find failure handlers was introduced.

### Background operations and durable completion

`OperationExecution` schedules a native background child and waits for its native completion. Independent execution branches can therefore proceed while inference or tools run. The operation token is separate from the background job token: cancelling the latter can suppress Elsa's completion delivery. A latched source is reconstructed from native state; CLR tokens are never serialized.

`tests/workflow_background.py` qualifies genuinely running Race participants, cooperative and non-cooperative losers, native unexpected faults, interrupted operations without a receipt, and recovery of a genuine queued native completion. The crash fixture commits Elsa's own completion receipt and kills the process before delivery. Restart delivers Success or Cancelled exactly once through native resumption and strict Join; it does not redispatch the operation. An absent durable receipt is not evidence that repeating an external operation is safe.

The host must wake its ledger dispatcher **after** native workflow state commits. A wake can race with an older dispatcher recording suspension. The ledger now preserves that wake using the existing resuming state and conditional state updates. The deterministic `NativeCompletionWakeupSurvivesAnOlderDispatcherSuspension` test covers this ordering. This is delivery coordination, not an additional workflow scheduler.

### Cascade coalescing and Race

Installed Elsa token flow can coalesce multiple synchronous incoming completions into one Cascade activation. It blocks other incoming connections when scheduling that activation, then consumes the applicable incoming tokens on completion. Xin must not assume one activation per Race contribution or ignore an unsuccessful first contribution while waiting for a second activation.

Race selects the first **settled** producer identified by native `SchedulingActivityId`, persists that winner, and signals its explicit cancellation subscribers. Success uses the producer's independently typed projected port. Failure or Cancelled uses the explicit operational continuation and preserves the original case and provenance. A late successful loser does not replace the winner or retrospectively become cancelled. Tests cover first Failure, first Success, all Failure and first Cancelled, in addition to running and suspended participants. No implicit failure recovery or custom contribution scheduler is needed.

### Presence, sessions and structured loops

The authoritative run value store is one discriminated checkpoint in native Elsa workflow properties. Native memory declaration alone could not distinguish uninitialised from explicitly null; the small internal union serialization therefore records presence and case explicitly. There is no second mutable run-value database. Session values and committed native Agent Framework sessions remain cross-invocation Xin state.

Structured Loop uses native While and a pinned child invocation per iteration. Each iteration receives fresh occurrence identity, value memory and cancellation sources, while admission preserves enclosing authority. Human/child restart, joined parallel iteration bodies and pinned body revisions are covered by real-host tests. Arbitrary cyclic data-flow is still rejected.

Human bookmark recovery also covers a crash after a response claimed a ledger run but before suspension was recorded. Known suspended bookmarks without ambiguous side effects can be rearmed. Persisted questions remain authoritative, and stale responses remain invalid.

### Remaining boundaries

Cancellation is cooperative and best effort. An uncooperative operation can finish successfully; cancellation does not undo effects. Missing completion evidence, uncertain effects and native faults retain their distinct lifecycle. These experiments do not prove behaviour for every external provider or third-party module, arbitrary graph cycles, or every instruction-level crash boundary. Native ARM64 execution requires an ARM64 host; cross-published packages do not qualify it.
