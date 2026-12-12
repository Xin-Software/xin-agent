# Intrinsic operational values

This document describes the implemented functional binding architecture. Author-configured cancellation requests cooperative operation cancellation; native path termination remains a separate mechanism. Qualification evidence and limitations are recorded in [the engineering report](functional-workflow-report.md) and [the implementation log](workflow-port-implementation.md).

## Contracts and execution

Public ports continue to declare T through ValueSchema. Internally each produced value distinguishes Success<T>, operational Failure and operational Cancelled. Missing is not a union case: it is absence of a produced value. A success wrapper is necessary to distinguish an application Failure object from an operational failure, and successful null from an uninitialised union. No operational wrapper is exported by module schema discovery or required in ordinary editor bindings.

Common activity infrastructure evaluates inputs and dispatches normal or explicitly configured recovery logic. Failure and Cancelled bypass normal logic. Propagation preserves provenance; it does not manufacture a new error at every activity. Unknown exceptions, integrity violations and uncertain side effects retain their native fault/recovery lifecycle.

Elsa alone activates activities. Producing any operational case does not activate a data consumer. Propagating an unsuccessful value completes the activated native activity normally, allowing the native completion token to reach Join. Publication still validates successful contracts and availability.

Multiple inputs must be evaluated in stable port order, independent of arrival order. The selection policy is Failure before Cancelled, then the first stable input ID within that case; all unsuccessful contributions remain associated with execution evidence. Cancellation cannot be recovered by an ordinary failure mode. Missing required inputs remain contract violations; absent optional properties remain absent. Ordinary fallback handles absence/null only, never operational failure or cancellation. This policy is unit-tested and applied by the common activity preflight. Evidence records all unsuccessful contributions without exposing their successful values.

For mutually exclusive application outcomes, an unsuccessful value must use an explicit operational continuation; it cannot choose an arbitrary application outcome or fan out. Publication requires this continuation for multi-outcome activities. It carries no public success schema. A Return reached only by operational paths may omit outcome and value; it propagates the operational terminal case without selecting an application outcome. On mixed successful/operational alternatives, availability is checked against the successful alternatives; operational-only paths bypass ordinary consumption. Parallel retains its explicitly declared fan-out; it is not a mutually exclusive outcome selector. Application outcomes and operational terminal status remain distinct.

## Cancellation

Author subscriptions request operation cancellation. They do not normally invoke Elsa CancelActivityAsync. A safely settled operation publishes Cancelled and completes normally. Native activity cancellation remains path termination; native workflow cancellation remains invocation termination. These mechanisms must have different tracing and authority checks.

Durable source identities and latched requests are persisted in native workflow state. Runtime tokens are reconstructed and never serialized. A separate operation token links subscriptions to a running operation without cancelling its Elsa background job. Requesting cancellation, settlement and publication are distinct transitions. A completed side effect is never retrospectively relabelled Cancelled; ambiguous results retain existing uncertainty handling.

Suspended operations must invalidate stale submissions and resume through native bookmarks to publish Cancelled. Child settlement must retain pinned contracts, arguments, authority and receipts. Return still rejects outstanding work. Race keeps its durable winner and explicit membership; losing operations must settle independently.

## Installed Elsa source investigation

Elsa remains 3.11.0. Its BackgroundActivityInvoker creates a detached context from persisted workflow state, invokes through native infrastructure, captures activity outputs/properties/bookmarks and queues resumption. Both success and fault resumption stop if the background job cancellation token is cancelled. Thus that token cannot be the cooperative operation token. Its local scheduler delegates to IJobQueue; restart delivery and Xin's dispatcher integration require qualification rather than an assumption of durable local jobs.

Captured state is activity-level. Authoritative native invocation variables must not be mutated independently by detached jobs: that would risk losing concurrent updates. Background operations should return their captured result through native resumption; the foreground native workflow turn owns authoritative publication. No second authoritative mutable value store is permitted.

## Implementation gates

1. Upgrade only to SDK 11.0.101 / C# 15; retain Elsa and qualify the unchanged execution semantics.
2. Compile generic native unions and test discriminated JSON round trips, defaults, null, overlapping application Failure, invalid tags and malformed payloads.
3. Integrate binding and common execution, including explicit multi-outcome operational continuations and all input-selection cases.
4. Qualify cooperative cancellation, native background resumption, strict Join and Race before relaxing existing cancellation/Join publication protection.
5. Integrate terminal receipts, Call Workflow, Inference and Agent. Agent envelopes are boundary adapters, not public deterministic port wrappers.
6. Remove historical representations and regenerate templates without migration code.
7. Run full unit, integration, recovery, browser, package and installer qualification. Report cross-publishing separately from native execution and measure against the framework-only baseline.

## Implementation map and current status

| Area | Implemented behaviour |
|---|---|
| global.json, Directory.Build.props, lock files, scripts and CI | .NET 11 baseline qualified; direct package versions retained. |
| Core/OperationalValue.cs | Native generic union, explicit internal serializer, common bind/map, deterministic multiple-input selection implemented and unit-tested. |
| Core/WorkflowData.cs | Shared operational binding evaluation implemented. Existing successful-only caller adapter delegates to it. |
| Elsa/WorkflowValues.cs | Individually addressed native operational variables replace the aggregate checkpoint. Small native properties retain selected outcome/source identities. Admission/session values use individual read-only lookups. |
| Elsa/WorkflowBlock.cs | Common preflight propagates unsuccessful inputs, logs bypass/provenance and supports explicit recoveryInput. Known contract failures produce operational Failure; unexpected exceptions retain native faulting. Multi-outcome continuation publication enforcement and operational-only Return are implemented and qualified. |
| Elsa/WorkflowCancellation.cs | Author subscriptions now invalidate suspended interactions or signal separate runtime operation tokens, publish Cancelled after settlement and complete normally. Human cancellation across restart and running native module cancellation through strict Join are qualified. Loop subtree cancellation across restart and through strict Join is also qualified; settlement includes every owned invocation occurrence. |
| Elsa/Execution.cs and persistence invocation receipts | Terminal operational receipts preserve original evidence through child invocation delivery. Native background resumption wakes ledger reconciliation after WorkflowStateCommitted, avoiding a stale-state race. |
| AI.Module/CallableModelActivity.cs, WorkflowModel.cs and AgentTools.cs | Inference propagates operational child completion without another turn. Agent receives JSON tool results with status failure/cancelled and original provenance. Callable model turns use the native background child when subscribed; the boundary qualification exercises both Inference and iterative Agent resumption. |
| ModuleActivity<TInput,TResult> | Keep successful CLR contracts and schema generation. Apply common operational binding outside substantive module logic. |
| Editor/protocol | Recovery binding and operational continuation controls are implemented, with server-provided recovery contracts and scoped error binding discovery. The functional, general authoring, governed-tool and independent-module Chromium journeys are qualified; the first three also passed through the TLS gateway. No public union schema is exported. |
| Historical paths/templates | Typed-only definitions, universal callable boundaries and rebuilt templates are implemented. Obsolete development databases require an explicit reset; no migration is provided. |

The native Join experiment verifies completion-token flow and checkpointed operational values through the installed Elsa serializer. Production integration is covered by workflow_operational.py, workflow_background.py and the callable/cancellation suites, including actual host termination and restart.

References: [stable SDK download](https://dotnet.microsoft.com/en-us/download/dotnet/11.0), [native C# union declarations](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/builtin-types/union).

## Native background integration findings

The operation is a native Task child of its owning Xin activity. Its pinned JSON must explicitly contain `runAsynchronously: true`; relying on the CLR attribute did not enable background execution in the installed descriptor projection. The background task returns an internal discriminated completion in its own captured properties. Only the resumed foreground owner publishes workflow values or admits callable children.

Cancellation subscriptions signal a separate operation token. Native job cancellation remains independent. A normal operation result arriving after a cancellation request stays successful; only a cooperatively cancelled operation with settled intent evidence produces Cancelled. Subscribed operations which have not started observe the durable latch without dispatch.

The local native job queue is not an execution replay guarantee. Recovery checks the native persisted bookmark queue for a completion receipt for every outstanding background operation. If all receipts exist and the pinned workflow, authority and child bookmarks remain valid, Elsa delivers those completions without dispatching the operations again. A missing receipt ends recovery as interrupted, or uncertain when evidence indicates ambiguous effects. Qualification kills the host after persisting the real native receipt and before delivery, then verifies successful and Cancelled completions through strict Join with one owner visit. Native background execution faults remain faults. Restart of already-produced operational values and suspended human interactions is separately qualified.

`BackgroundActivityExecutionCompleted` occurs before the final native state commit. Waking the ledger there could re-read the old suspended state and lose the wakeup. The integration marks the native context and wakes on `WorkflowStateCommitted` instead; the running-cancellation strict-Join test verifies this sequence.

## Operation authority and accounting

A short-lived internal OperationScope admits work during native suspension only for its owning run and occurrence. It does not grant resources. Provider and tool entry points still validate policy, budgets, resource scopes and approvals. Cancelled scopes cannot begin new effects. Parallel provider reservations may coexist only while their different occurrence scopes are active; orphaned or uncertain reservations remain blocking. Native whole-workflow cancellation signals all active operation leases. The cancellation reconciliation lease itself is not interruptible by that same signal.

Local tool intents now record their owning visit. Operation settlement examines that visit and its owned child invocations, rather than misclassifying another live parallel operation as uncertainty. Return still checks the entire invocation. Development databases without this occurrence column must be reset; no migration is supplied.

Human Choice menus do not include operational continuations. Public successful port contracts never include the internal union. Recovery binding discovery accepts `recovery: true` to offer the standard `error` contract; ordinary bindings cannot access it. The server remains authoritative about which activities can recover and which input guarantees apply.

The refinement review combines available operational data sources with execution continuations before evaluating successful expressions. It preserves lazy optional fallbacks and does not evaluate missing paths or conversions merely to propagate an existing unsuccessful result. See [the storage and functional-input review](functional-refinement-review.md) for qualification and measured optimisation limits.

The [native memory implementation report](native-memory-implementation.md) records the current storage architecture, persistence configuration, development reset requirements and executed qualification.
