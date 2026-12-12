# Typed workflow ports with native Elsa execution

Development design for review before implementation, revised after the explicit Merge/Join and callable Inference review on 11 December 2026. The subsequent decisions on explicit boundaries, cancellation, aggregation and scopes below are settled. Execution structure and publication-time data availability validation use Elsa semantics. Elsa owns scheduling and durable execution. Xin owns strongly typed authoring, contracts, agent/tool integration, explicit cancellation configuration, resource governance and execution evidence.

The original feedback is in [implementation-round-notes.md](implementation-round-notes.md). Verified source findings and isolated experiments are recorded in [Elsa investigation](elsa-port-investigation.md). Existing behaviour is described in [typed-workflows.md](typed-workflows.md); its compatibility guidance will change during implementation.

The [intrinsic operational binding revision](functional-bindings.md) governs failure propagation and cooperative operation cancellation. Implementation is gated on the framework-only .NET 11 baseline and native qualification.

## Decisions

1. Use typed workflows exclusively. Remove historical untyped authoring/execution and migration tooling. Recreate templates as typed definitions. The product has no deployed users requiring migration.
2. Every workflow has typed input and output contracts and is callable. Tools and workflows must be explicitly assigned to an Agent and remain subject to effective resource grants.
3. Configure providers and models on Agent and Inference activities, including existing typed dynamic bindings. Remove those controls from workflow creation.
4. Declare types on data input and output ports. Different outputs of one activity can carry different types.
5. Separate execution connections, typed data bindings and cancellation subscriptions. Cancellation relationships confer no data or execution authority. Execution connections activate activities through Elsa. Data availability alone never activates an activity.
6. Each data connection supplies its source port's value to a destination with a declared compatible contract. Paths joining cannot broaden that type or infer a union.
7. Reject concurrent contributions to one scalar input. Authors must aggregate explicitly. Mutually exclusive paths may supply the same input when every source satisfies its contract.
8. Choice options have stable identifiers, editable labels and independent typed literal values. Bound option values are deferred.
9. Use a null-valued output for completion without a payload. There is no special Success data type. Retain a reusable Failure contract and expose ordinary values directly without requiring Result wrapping or unpacking.
10. Require exactly one terminal workflow outcome per invocation. Application Failure, execution faults, cancellation and uncertainty remain distinct.
11. Keep conversion, text formatting and optional-value fallback as distinct operations.
12. Distinguish alternative-path Merge, strict Join and cancelling Race. Retain single-request Inference with independently typed callable outcome ports. Prefer explicit loop boundaries and Elsa execution identity. Validate dependencies at publication; do not compile a separate Xin runtime dependency scheduler.

## Execution connections and data ports

An execution connection identifies a source execution outcome and a destination activation point. A data connection identifies a source value port and a destination typed input. An outcome can identify which value outputs it produces, but a data edge does not confer permission to execute its consumer.

An activity with a compatible value already available still needs an execution activation. In particular, data produced before a confirmation must never cause the protected operation to bypass the confirmation route.

Each data input has a stable identifier, display name, schema and required/optional declaration. Each data output has a stable identifier, schema and association with applicable execution outcomes. The exact public serialization remains to be designed. Expose separate execution and data edges clearly in the editor and API.

Reuse ValueSchema directional structural compatibility, including its existing safe Integer-to-Number widening. String-to-Integer requires explicit conversion. All possible incoming sources must independently satisfy a scalar input's fixed contract. Reject sources that can contribute concurrently to that scalar port, even if they share a type. Aggregation requires an explicit activity and collection contract.

## Native scheduling activities

Authors establish scheduling through catalogue activities projected into native Elsa constructs.

| Authoring construct | Proposed token-mode projection | Authoring contract |
|---|---|---|
| Condition | Native FlowDecision or equivalent typed outcome activity | Select exactly one execution path. |
| Parallel | Native FlowFork or structured Parallel | Activate the declared branches. |
| Merge | Explicit catalogue node carrying native `mergeMode = Cascade` metadata | Converge mutually exclusive paths once for the current activation. Publication must prove exclusivity. |
| Join | Explicit catalogue node carrying native `mergeMode = Merge` metadata | Wait for every expected forward execution path. All incoming paths must be activated in the enclosing region. |
| Race | Projection gated on explicit-membership cancellation qualification; do not expose native Race metadata unchanged | Select one completion durably, signal its cancellation source, and continue without claiming losers have settled. |
| Loop | Qualified structured For/While or equivalent native container | Repeat a defined region with native execution identities. |
| Wait | Native Event/bookmark or qualified wait activity | Suspend until a defined event and resume durably. |

These authoring names intentionally differ from native mode names. Authoring Merge uses Cascade metadata in the proposed mapping; native Merge implements authoring Join. Catalogue nodes can be simple native-completing activities with metadata. They do not implement scheduling algorithms. An explicit Merge node makes intent visible even though metadata on an ordinary native activity can provide the same scheduling behaviour.

The extended installed-version probes support the Merge/Join mapping for the tested structured graphs. Cascade converged nested mutually exclusive paths without cancelling unrelated waits; when both contributors actually executed, it ran downstream twice. Consequently exclusivity is a publication requirement. Stream also handled the valid alternatives tested, but its opportunistic upstream check gives less explicit semantics for other shapes. Do not expose Stream as the default authoring Merge.

Strict Join rejects direct convergence of mutually exclusive alternatives. Authors first use Merge inside the conditional branch, then send the resulting branch completion to Join. For conditional parallelism, both the review and skip-review paths reach Merge, and that single region completion joins the tests branch. This makes the expected contributors explicit.

Recommendation for review: use explicitly selected token-based execution for the new structured port model. The extended experiments establish suitability for explicit constructs; lack of WaitAllActive equivalence is not a reason to reject tokens. Counter mode remains the current production configuration and is a viable comparison baseline, but its ordinary activities use implicit WaitAllActive and ignore token merge metadata. The proposed authoring contracts fit explicit token metadata well. This is an architecture recommendation with bounded qualification, not a production mode change.

Pin execution mode and projection semantics with each published revision. Recovery must restore the same choice. Prefer metadata nodes over relying on FlowJoin's differing mode mapping and static-flag cancellation path. The previous Race/Race mapping is withdrawn: native ancestor cancellation does not implement explicit subscription membership. Token mode remains recommended for Merge and Join. Race requires a qualified native-backed adapter and cannot undo external side effects.

Format text executes after the author's Join, reads and validates its data inputs, then emits a String. It does not wait for data arrivals or activate itself when its inputs become available.

## Required, optional and unavailable inputs

Required/optional governs validity at activation, independently of scheduling. A required input must have a value when Elsa activates the activity. A present null satisfies availability only if the declared schema permits null. An optional input may be absent with explicitly defined handling or fallback.

The earlier proposal to make every ordinary activity wait until all connected inputs resolve is superseded. Pending work belongs to the native execution structure. Missing required data at activation is a validation/runtime contract failure, not an instruction to create a second scheduler.

For an optional input from an alternative path, the validator must establish that the path decision precedes the consumer. If the selected path produces no value, the input is absent. If an upstream parallel producer could still deliver it, require explicit execution ordering or synchronisation; do not silently use whichever values happen to have arrived.

Xin must preserve missing versus null versus default values. The native probe read zero from an uninitialised Int32 variable and null from an uninitialised String variable. Native CLR defaults alone are insufficient for Xin's strict contracts. Evaluate a small presence-aware value adapter or native memory-presence checks during projection work. Any additional metadata should validate data at activation and must not schedule activities.

Uncertain side effects block safe continuation through existing execution/recovery mechanisms. Uncertainty cannot become an absent optional value or an ordinary safely retryable Failure. Waiting indefinitely for a user or a nonterminating producer remains a workflow liveness concern; publication need not prove termination.

## Native values and durable state

Prefer native Input<T>, Output<T>, variables, memory references and expressions beneath the public language-independent schemas. The investigation exercised two native inputs and outputs, workflow-scoped variables and JSON-looking strings across separate processes using Elsa Dapper/SQLite persistence. Explicit WorkflowStorageDriver configuration was required to preserve the tested variable values.

Derive module contracts from native metadata where representable. Preserve ModuleActivity<TInput,TResult> as a useful structured contract while investigating multiple native ports. Unsupported CLR contracts must produce registration diagnostics. No CLR assembly names or Elsa serialization details should leak into public ValueSchema contracts.

Review block_values and routed input storage for removal as authoritative run data. RouteInput currently replaces one `input.<target>` value. Native run storage should become authoritative where qualified, with Xin retaining execution evidence, governance records, human questions, tool receipts and session state required by its public semantics. Cross-run session variables require their existing lifecycle and atomic mutation guarantees; native per-workflow storage does not automatically replace them.

Select one authoritative owner for each value. Evidence may record snapshots, but must not become a competing mutable execution store. Qualification must establish recovery of structured JSON, absent/null values, typed variables, child results and native output references before deleting custom storage.

## Presence and lexical lifetime contracts

| State | Present | Logical value |
|---|---|---|
| Uninitialised | No | None |
| Supplied zero | Yes | 0 |
| Supplied false | Yes | false |
| Supplied null | Yes | null |
| Supplied empty string | Yes | Empty string |
| Skipped optional output | No | None |

Never infer presence from CLR defaults. Investigate native memory presence first, then a small internal presence-aware value stored in native memory, then additional Xin storage only if demonstrably necessary. Native memory declaration is not necessarily production of a value. Public contracts remain ordinary JSON values, nullable schemas and optional properties. No internal wrapper leaks to tools or model arguments. Native Elsa storage should be the sole authoritative run-value store.

| Scope | Lifetime |
|---|---|
| Activity output | One native execution occurrence |
| Loop-local variable | One iteration |
| Workflow variable | One invocation |
| Session variable | Across invocations in its session |

Previous-iteration outputs cannot satisfy current references. Carry state explicitly through a declared variable or deliberately defined loop-carried mechanism. Qualify native structured loops, memory ownership and execution identity before adding correlation. Reject references whose scope cannot be established.

Resource authority follows the occurrence too: intersect admitted invocation authority, current operator policy, enclosing execution scope, restrictions on current contributing paths and configured selection. Join intersects its current contributions; Merge inherits its selected path. Do not accumulate restrictions from unrelated prior visits. Enclosing restrictions persist into every iteration, so a new iteration cannot restore denied privileges. Cross-child propagation remains explicitly bounded. Data and cancellation edges grant no resource access.

## Deterministic construction

Construct Object selects an existing or inline object schema and exposes individually typed property inputs. Requiredness follows that schema. Omit absent optional properties, preserve explicit null only where permitted, and reuse structured construction and ValueSchema validation.

Construct Array selects an item schema and a declared ordered list of typed input ports. Ordering follows the configuration, never arrival order. Initial rule: ports are required by default; an explicitly optional item port omits its item when absent, preserving the relative declared order of remaining items. The inspector must state this omission policy. A present null is an item only if the item schema allows it. Never insert null placeholders implicitly.

Neither activity synchronises or starts on data arrival. Authors arrange Join or other native ordering before construction. Concurrent scalar contributors remain invalid.

## Standard Failure

Use a small closed object with required String `code` and String `message`. Codes are stable and machine-readable; messages are safe for workflow consumption. Optional `evidence` is a closed object containing required String `runId` and String `visitId` when supplied. Reuse existing authorised evidence lookup. Possession of this reference grants no access. Do not include raw arguments, credentials, arbitrary exception text or an untyped `details` field.

Application-specific failures use independently declared contracts and ports, such as ReviewFailure. Null is valid for a notFound outcome. Application outcomes, handled activity failures, execution faults, cancellation and uncertainty remain distinct. No generic retryability claim is implied.

## Choice, conversion and text formatting

Choice questions are String inputs with compatible literal, reference, template, property, fallback or conversion bindings. The general `has` operation yields Boolean and cannot directly supply a String prompt.

Each option has a stable identifier independent of its label and its own type and literal value. For example, Retry can emit Integer 3 and Explain can emit a String. Only the selected output is produced. Persist and validate the selected identifier and pinned option definition. Preserve question ownership, authority, expiry, idempotency and durable resumption. Renaming a label must not change the option identity.

Provide explicit conversion activities, such as Integer to String, with defined culture-independent formatting and failure behaviour. Reuse existing conversion semantics where appropriate.

Reshape the current Coalesce activity into a text formatting activity, provisionally Format text. Authors declare each input's type and configure a template. Define formatting of numbers, Booleans, objects, arrays and null, and require explicit handling of absence. Retain optional-value coalescing as a separate fallback operation. Synchronisation belongs in Join or other native execution structure preceding formatting.

## Universal callable contracts and terminal outcomes

Every workflow declares its public input and terminal outcome contracts independently of its implementation. Exactly one Workflow Input activity is automatically created and cannot be duplicated or removed. Its typed output ports derive from the declared input contract, including an unambiguous whole-input value and property projections where supported. Stable property/port identity mapping remains a serialization detail. Input is the invocation entry, not another freely activated producer.

Return activities are freely placeable. Each selects an existing declared terminal outcome and accepts its typed value. Multiple Returns may select the same outcome if execution guarantees exactly one terminal outcome per invocation. Editing Return never implicitly modifies the public contract. Changes to that contract revalidate its implementation and callers.

A workflow can return its requested object on one outcome and a reusable Failure value on another. Completion without meaningful data carries null. Use the standard Failure contract specified below. Faults, cancellation and uncertainty keep their execution status semantics.

Require exactly one terminal outcome for a completed invocation. Validate competing parallel Return paths, missing terminal paths and incompatible return values. Add runtime enforcement at the workflow boundary for dynamic cases. Native Finished status alone is insufficient: the counter WaitAll alternative probe finished without visiting its downstream observer. Return neither waits for nor cancels outstanding work. Authors must synchronise or explicitly cancel and await settlement before Return. Reject provable outstanding branches at publication. At runtime, unresolved operations and uncertain side effects prevent successful completion. A cancellation request alone does not establish settlement. Do not project Return through a native completion operation that silently cancels children. Its sole responsibility is committing one selected terminal outcome and validated value.

### Stable workflow outcomes and callable assignments

Each workflow outcome has a stable ID, display label and schema. Each callable assignment on a parent activity has a stable assignment ID, display label, pinned workflow revision, trusted argument bindings and effective authority configuration. These IDs are independent of names, labels and revision strings.

Project data and execution outcome port identities from the tuple `(assignmentId, outcomeId)` in a reserved callable namespace. Use an unambiguous encoded identifier in the API; display names such as `review-code.accepted` are labels. Keep ordinary `response` and activity `failed` identities in separate namespaces to avoid collisions. Two assignments of the same workflow can carry different trusted arguments and must remain distinguishable.

A deterministic Call Workflow activity projects each pinned workflow outcome as its own typed output and execution outcome. Accepted may carry ReviewResult, Clarification required may carry String and Rejected may carry Failure. The selected terminal outcome activates the matching route and supplies its logical value directly.

Publication resolves every configured callable assignment and its outcome schemas. All possible contracts are known and pinned. Dynamic callable selection only narrows this configured set; it cannot introduce a new revision, assignment or outcome contract.

Display-label changes preserve IDs and connections. Updating an assignment's revision is an explicit draft action. Match outcomes by stable ID, revalidate changed schemas and connected consumers, and diagnose removed outcomes. Preserve invalid connections for correction in the editor. Never silently rename, disconnect, coerce or rebind a published output. Existing published executions retain their original pinned assignment and outcome contracts.

### Inference callable outcomes

Inference makes one model request. It can emit a direct response or invoke one selected configured callable workflow. It performs no additional inference turn to transform the callable result.

| Output | Contract and trigger |
|---|---|
| response | String by default, or the configured structured response schema, when the model returns a direct response. |
| search-knowledge.found | Pinned SearchResult schema when that assignment returns its found outcome. |
| search-knowledge.not-found | Null when that assignment returns its not-found outcome. |
| review-code.accepted | Pinned ReviewResult schema when that assignment returns accepted. |
| review-code.rejected | Pinned Failure schema when that assignment returns rejected. |
| failed | Safe activity Failure contract for a recoverable provider, contract or child execution failure. |

The ordinary response schema applies only to the response port. Validate a callable result against its selected pinned workflow outcome and projected port. Remove the existing requirement that callable results be assignable to the Inference response schema, from both static and runtime validation. Do not infer a common type, introduce a union or force a Result envelope on deterministic connections.

Keep the single-call restriction and validate the entire model reply before child admission. Multiple callable requests, unknown assignments or unknown call identities are invalid; reject before dispatching any child. When a reply includes one valid call plus accompanying text, the callable outcome is the sole activity result. Define provider-specific parsing consistently; an empty reply without a usable response or call is a response failure.

A child application outcome such as rejected is a completed callable invocation. Its port is distinct from the Inference activity's own failed outcome. Cancellation and uncertainty retain their existing execution/recovery semantics and cannot be converted into successful application results.

Persist the selected assignment ID, pinned workflow revision, original provider call ID, admitted input including trusted values, child identity and selected outcome receipt. Resume the same child and deliver that outcome once. Do not reselect a callable, issue another model request or reevaluate an already admitted operation's trusted inputs during resume.

### Agent callable results

Agent retains iterative inference. It invokes explicitly assigned tools/workflows, supplies the selected outcome and logical value to the model, and can continue its inference loop. Use a model-facing envelope such as `{"outcome":"accepted","value":{"summary":"..."}}`, with the stable workflow outcome ID. Preserve the original model tool-call identifier through durable receipts. Ordinary deterministic connections consume the logical value directly.

Keep per-assignment trusted arguments separate from model arguments. Project trusted fields out of each model-facing schema, reject model attempts to supply them, and validate the complete admitted input. Restrict dynamic selection to the configured assignments and intersect resource grants at the existing governance boundaries.

The current source contains a “Tools and callable revisions” control; investigate its discoverability and extend it to make assignment identity, pinned revision, trusted arguments and projected outcome contracts inspectable.

## First-class cancellation

Cancellation is best effort: a request does not promise immediate interruption, rollback or confirmed settlement. Cancellation is a third relationship, independent of activation and typed values. Descriptors expose stable source IDs and cancellation capability information. Subscriptions reference those sources through ordinary activity configuration. The inspector and optional graphical edges edit the same canonical relationship. Sources are discoverable before their signalling activity executes.

A source is an execution capability, never a JSON value or model-generated identifier. Its definition ID is pinned with the workflow; its runtime identity includes the workflow invocation and owning native scope occurrence. Create its logical lifetime at scope entry, not at the signaller's first execution. Multiple subscriptions have linked-token semantics: any applicable signalled source requests cancellation. Signalling is idempotent and latched until that source occurrence ends. Late activation observes the latch before dispatch. Loop iterations get separate sources unless explicitly subscribing to a visible enclosing source.

Use cooperative operation cancellation for author subscriptions, completing with an internal Cancelled value. Reserve native context cancellation for explicit path termination. Reuse native bookmarks and persisted execution properties. A native .NET token alone cannot encode durable subscriptions. Installed-version evidence shows targeted bookmark cancellation is available, but does not establish a durable named source, linked token or future-activation latch. A small Xin adapter may persist these capabilities through native state and reconstruct in-memory tokens at activation/recovery. It must not schedule work or duplicate Elsa's execution state. Do not claim that cancelling an Elsa context proves an external operation stopped.

Cancellation may flow to a child only through its authorised admitted parent-child relationship. It must not address unrelated invocations or sessions. Source IDs supplied by models/tools cannot add subscriptions. Discovery is scoped to the author's valid enclosing sources. Native subtree cancellation also needs validation: subscribing a container must explicitly mean its descendant execution scope, never unrelated graph ancestors.

### Race and settlement

Race accepts declared completion participants and records exactly one winning completion per occurrence before exposing it. Use serialised native event processing with a durable idempotent winner receipt. Simultaneous arrivals are ordered by committed processing order, not wall-clock timestamps; the persisted first accepted completion wins. Duplicate or later arrivals cannot change it. The winner selects the corresponding independently typed output and signals the source. Cancellation is sent only to explicitly subscribed occurrences, excluding already completed work.

Normal application outcomes, including rejection, are completions. Execution faults and cancelled participants are not successful winners. Initially a fault retains fault handling and an all-cancelled race cannot report successful completion. Qualify participant failure/settlement projection before exposing unrestricted Race. Cancellation of scheduled subscribers must prevent dispatch, completed subscribers need no rollback, suspended subscribers require bookmark/question invalidation, and running inference/tools require cooperative cancellation and execution evidence. Child cancellation must preserve invocation receipts and original model call identities.

Race winning and losers settling are separate events. Authors needing settlement must explicitly await it before Return. Investigate native structured containers and completion/cancellation notifications for an explicit await-settlement projection. Safely cancelled operations must complete normally and contribute native tokens to strict Join. Native path termination still cannot satisfy those joins. If native containers cannot report settlement for explicit subscriptions, a bounded native-bookmark adapter may observe subscribed occurrences and existing intent receipts; no new task scheduler. Its exact projection remains a qualification gate.

Track cancellation requested, cancellation confirmed, completed, failed, interrupted and uncertain distinctly using existing execution evidence. External effects cannot be undone by cancellation. Do not retry a losing operation automatically. Return remains blocked by unresolved/uncertain operations even if native activity state says Canceled. Timeout and explicit Cancel can later signal the same abstraction without Race-specific policy.

## Public graph and editor

Use stable IDs for activities, execution outcomes, data ports, cancellation sources and callable assignments. Labels are editable independently. Contract changes revalidate consumers. Keep execution connections, typed bindings and cancellation subscriptions logically separate in the public representation. Final field names and encoded composite IDs follow the existing API and binding conventions after projection qualification.

One canonical binding must support both inspector selection and graphical data edges. Likewise one subscription supports inspector and graphical cancellation editing. Do not persist two mutable copies of either relationship. Execution edges identify source activity/outcome and target activation; data bindings identify source activity/port and destination input; cancellation subscriptions identify source capability and subscribed activity within its valid scope. Runtime occurrence IDs are resolved internally, not fabricated by clients.

The default canvas emphasises execution. Offer selective data/cancellation visibility, distinct port shapes and connection styles, visible types and compatible-target feedback. Source discovery and server diagnostics identify the activity, port, path or subscription and a corrective action. Keep deep validation server-authoritative and hide Elsa internals from ordinary authoring.

## Publication-time dependency validation

Analyse whether the chosen execution structure guarantees required data availability at activation. Use port contracts and native activity scheduling metadata, rather than inspecting arbitrary activity code.

Reject incompatible connections, unavailable required values, missing parallel synchronisation, concurrent scalar contributors, unresolvable prerequisite cycles, invalid cross-iteration references and outputs unavailable on the chosen outcome. Validate each explicit region: Merge contributors must be mutually exclusive, Join contributors must all complete in the same activation, and Race cancellation must affect only explicitly subscribed occurrences in its declared scope. Validate source visibility and lifetime, including future subscriptions and loop boundaries. Reject Return paths that can precede settlement of parallel work. Reject Condition alternatives wired directly into strict Join and Parallel contributors wired into alternative Merge. Recommend an inner Merge followed by Join for conditional parallelism. An optional input must also have defined presence/absence semantics at activation.

Provide specific diagnostics. For example, identify that `Format.summary` is produced on a parallel branch not guaranteed complete, and recommend a Join before Format. Include source/destination ports and relevant execution paths without sensitive values.

Use explicit loop boundaries and native identities to validate scope. Permit declared loop-carried variables with initialization and update rules. Reject arbitrary cyclic data graphs whose execution prerequisites cannot be established under the supported Elsa constructs. Do not attempt general termination analysis.

Full analysis runs during validation/publication, including imports and administrative entry points. A moderately expensive bounded publication check is acceptable. Cache immutable contract/analysis results only as useful for validation and diagnostics; there is no Xin runtime dependency plan to execute. Editing can use immediate local type checks and debounced server analysis. Pin descriptor and execution semantics affecting published revisions.

## Investigation outcome and remaining implementation gates

The extended native probes support token-based execution for explicit constructs, including nested conditions inside parallel work, strict joins, alternative convergence, repeated structured-loop activations, unrelated-branch preservation and process restart. Source inspection and tests confirm that the counter baseline ignores token merge metadata; either mode needs an intentional projection. The recommendation now favours tokens for the proposed model.

Xin resource-scope intersection is application functionality, not native Elsa token functionality. Direct tests of the production RouteInput store confirmed intersection, selected-path propagation, narrowing and persistence. They also confirmed that the current run/activity key accumulates intersections across repeated visits. The revised model must associate grants with native execution occurrences and contributing execution paths. Alternative Merge uses the selected contribution; Join intersects all contributing scopes; Race uses the winner subject to inherited authority. Neither data bindings nor cancellation subscriptions confer execution grants. This is governance bookkeeping, not a scheduling mechanism.

The functional decisions are settled. Remaining implementation investigations are exact serialization/ID encoding, native presence and memory scope projection, cancellation latching/token reconstruction/settlement, atomic winner and terminal receipt handling, and occurrence-scoped governance integration. These are qualification gates, not invitations to reopen the agreed public semantics.

Remaining qualification includes hard crashes, actual Xin approval interactions in the new projection, whole-run cancellation, side effects in losing Race branches, more deeply nested/irregular graphs, native structured memory and full governance integration with token execution. No additional scheduler is proposed to resolve these gaps.

## Implementation map

| Area | Required investigation or change |
|---|---|
| [WorkflowDesign.cs](../src/Xin.Agent.Core/WorkflowDesign.cs) | Represent execution, typed data and cancellation relationships distinctly, identify stable sources and ports and Choice options, make contracts universal, project qualified native scheduling activities. Current generated edges all target `In`. |
| [BlockDescriptors.cs](../src/Xin.Agent.Core/BlockDescriptors.cs), [ModuleActivity.cs](../src/Xin.Agent.Elsa/ModuleActivity.cs) | Expose per-port schemas, requirements, outcome availability and native scheduling descriptors. Reuse native typed metadata. |
| [WorkflowData.cs](../src/Xin.Agent.Core/WorkflowData.cs), [ValueSchema.cs](../src/Xin.Agent.Core/ValueSchema.cs) | Resolve schemas per port, validate bindings/presence at activation and compile public bindings into native value access where practical. Preserve structural compatibility. |
| [WorkflowConnections.cs](../src/Xin.Agent.Core/WorkflowConnections.cs) | Extend publication-time path/parallel analysis for explicit joins, alternatives, scalar conflicts and structured loop scopes. Produce actionable diagnostics. |
| [HostApplication.cs](../src/Xin.Agent.Hosting/HostApplication.cs) | Explicitly register qualified FlowJoin/FlowFork/loop/wait activities and configure token mode for the proposed projection after approval; qualify Merge/Cascade and Join/Merge; gate Race on explicit-membership cancellation rather than native ancestor cancellation. Investigate stable per-revision mode restoration. |
| [WorkflowLibrary.cs](../src/Xin.Agent.Elsa/WorkflowLibrary.cs) | Validate/publish/import the revised representation; update discovery, templates and pinned execution semantics. Remove historical workflow compatibility. |
| [WorkflowBlock.cs](../src/Xin.Agent.Elsa/WorkflowBlock.cs), [BuiltinActivities.cs](../src/Xin.Agent.Elsa/BuiltinActivities.cs) | Replace single input/result assumptions with native port projection and typed completion. Implement Input/Return, literal Choice outputs, Construct Object/Array and separate conversion/format/fallback operations. Add native-backed cancellation hooks without a scheduler. Keep activation under Elsa. |
| [PersistenceContracts.cs](../src/Xin.Agent.Core/PersistenceContracts.cs), [ResourceScopes.cs](../src/Xin.Agent.Persistence.Sqlite/ResourceScopes.cs), [WorkflowBlock.cs](../src/Xin.Agent.Persistence.Sqlite/WorkflowBlock.cs) | Audit custom block/routed data for replacement by native workflow storage. Retain receipts, evidence, authority and atomicity; replace run/activity-only scope accumulation with native occurrence-aware propagation. Do not add contribution ledgers or input-arrival schedulers. |
| [Sessions.cs](../src/Xin.Agent.Persistence.Sqlite/Sessions.cs) | Preserve typed cross-run state and session revision lifecycle while removing workflow-level inference configuration where applicable. |
| [WorkflowInvocation.cs](../src/Xin.Agent.Core/WorkflowInvocation.cs), [Catalog.cs](../src/Xin.Agent.Core/Catalog.cs) | Stable workflow outcome IDs, callable assignment IDs, pinned per-outcome contracts and explicit resource assignment. |
| [Composition.cs](../src/Xin.Agent.Elsa/Composition.cs), [WorkflowInvocations.cs](../src/Xin.Agent.Persistence.Sqlite/WorkflowInvocations.cs) | Native child suspension/resumption and exactly-one-outcome delivery; receipts retain assignment, revision, provider call ID and terminal outcome ID. |
| [AgentTools.cs](../src/Xin.Agent.AI.Module/AgentTools.cs), [CallableModelActivity.cs](../src/Xin.Agent.AI.Module/CallableModelActivity.cs), [WorkflowModel.cs](../src/Xin.Agent.AI.Module/WorkflowModel.cs) | Remove the common Inference result check in WorkflowData validation and ResumeTools/ValidateResult. Project each callable outcome independently; retain one-request/one-call enforcement. Encode Agent outcome/value tool results with original call IDs. |
| [Protocol.cs](../src/Xin.Agent.Hosting/Protocol.cs), [openapi.json](openapi.json), [rpc.schema.json](rpc.schema.json) | Port contracts, execution/data/cancellation relationships, source discovery, validation diagnostics, outcome encoding and capability discovery. Reject incompatible client edits. |
| [editor.mjs](../clients/web/static/editor.mjs), [data-editor.mjs](../clients/web/static/data-editor.mjs), [graph.mjs](../clients/web/static/graph.mjs) | Default to execution flow; selectively display data and cancellation relationships using the same canonical bindings as the inspector; render native scheduling controls and typed ports; author Choice literals; show tool assignment; remove creation-time inference controls. |
| [workspace.html](../clients/web/templates/workspace.html), [workspace.go](../clients/web/workspace.go) | Universal start/return contracts, stable option IDs and native waiting/fault/uncertainty presentation. |
| [typed-workflows.md](typed-workflows.md), [examples](../examples) | Typed-only guidance and recreated templates; obsolete migration tooling has been removed. |

Cancellation integration must additionally review the existing run-dispatch cancellation boundary, human-question persistence, provider request tokens, governed tool intent tracking and child admission/resume. Reuse their evidence and authority checks. Add source/subscription metadata to descriptors and publication validation; store latches/winner decisions in the qualified native occurrence state. Reconstruct runtime linked tokens without serialising them. Cancellation must not be converted to the ordinary recoverable `failed` route by broad exception handling in WorkflowBlock. Qualify atomic persistence/event delivery before integrating Race. These are changes to existing execution adapters, not a separate cancellation database or scheduler.

## Implementation sequence and qualification gates

1. Retain the agreed architecture and token recommendation. Complete explicit cancellation, settlement, scope and storage experiments before exposing Race. Implementation progress and executed qualification are recorded in workflow-port-implementation.md.
2. Specify stable public ports, three relationship kinds, native activity projection and callable outcome representation. Prototype native memory/presence handling and Return semantics in isolation.
3. Implement server-authoritative type and availability validation, then integrate native execution/value projection. Remove obsolete untyped paths and competing run-value storage only after recovery qualification.
4. Update APIs, client authoring, built-ins and universal callable integration. Recreate templates and examples.
5. Execute existing qualification plus focused new server, browser and recovery coverage. Update operational documentation and measure publication/runtime performance.

Use existing [authoring](../tests/workflow_authoring.py), [invocation](../tests/workflow_invocation.py), [tool](../tests/registered_tools.py), [module](../tests/qualification/ModuleAuthoring), [graph](../clients/web/tests/graph.test.mjs) and [browser](../clients/web/tests/browser.py) qualification. The [isolated Elsa probes](../tests/qualification/ElsaPorts) are investigation fixtures and do not certify the proposed Xin integration.

Acceptance coverage must include explicit Merge/Join/Race contracts, invalid cross-construct connections, both arrival orders, unrelated branch preservation, optional presence/absence, required input rejection, concurrent scalar rejection, explicit aggregation, confirmation within parallel work, restart during joins, structured loops and loop-carried values, parallel execution inside loops, multiple native ports, fault/cancellation/uncertainty, exactly one Return and preservation of model call IDs. Verify that supplying data cannot independently activate an approval-protected activity. Add Inference cases for direct text/structured response, every independent callable outcome, null and JSON-looking strings, unknown/multiple calls rejected before admission, dynamic subsets, label changes, revision upgrades with removed/changed outcomes, suspension/restart and exactly-once delivery. Verify Agent envelopes and trusted arguments separately from deterministic port values. Qualify resource-scope intersection and reset/isolation across repeated native activations.

Measure publication analysis separately from runtime value resolution and native scheduling. Bound large-graph analysis and caches. Optimisation must preserve strict validation and resource authority.

### Additional qualification gates from the settled decisions

- Input auto-creation, exactly one Input, contract edits independent of Return, several mutually exclusive Returns selecting one outcome, duplicate terminal delivery, missing Return and Return with live/uncertain work.
- Presence for every state above across native ports, variables, objects/arrays, skipped paths, loops, human responses, child results and restart. Verify no duplicate authoritative value store.
- Construct Object omission and null, Construct Array required/optional items and stable ordering under reversed branch completion.
- Cancellation of precisely subscribed occurrences, multiple linked sources, source-before-signaller subscription, signal-before-activation latching, duplicate signals, scheduled work, completed work, suspended questions, running providers/tools and admitted child workflows.
- Restart after winner selection and before cancellation delivery, duplicate completions, stable winner, restored latch and token reconstruction. Hard-crash windows and settlement receipts must be tested, not inferred from orderly restarts.
- Cancellation loop isolation, enclosing source lifetime, nested scopes, unrelated concurrent work, subscription edits in drafts versus pinned executions and rejection of forged/cross-invocation source references.
- Resource restrictions at loops, Merge/Join, child invocations and dynamic resource selection. Verify parent restrictions cannot be escaped and prior independent occurrences do not over-narrow the next one.
- External effects completed before cancellation, confirmed cancellation versus merely requested, interrupted/uncertain outcomes and no automatic retries. Native Canceled status is insufficient evidence of external settlement.
- Browser configuration through both canvas and inspector, canonical round trips, rename stability, incompatible type/subscription diagnostics and default execution-focused presentation.

## Implemented scope refinements

The current native Loop uses a pinned callable body with an explicit repeat outcome. Each iteration receives the previous repeat value in a fresh child invocation; its run values, cancellation sources and local resource restrictions therefore have an unambiguous lifetime. Native Elsa While owns repetition. This establishes a practical structured-loop boundary without custom iteration correlation. An inline nested-region editor and implicit access to parent variables are not part of this implementation.

Cancellation is best effort as agreed. The adapter now uses cooperative operation cancellation and durable source latches as specified in functional-bindings.md. Native background tasks allow sibling progress; uncooperative work still requires explicit settlement. Race uses ordinary native Cascade activation with one durable winner, explicit subscriptions and an explicit settlement activity. The real-host recovery tests and remaining crash-window qualification limits are recorded in the implementation report.
