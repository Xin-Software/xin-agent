# Workflow port implementation progress

The approved architecture remains [workflow-port-design.md](workflow-port-design.md). Implementation is incremental. This report records the working increments below, not completion of the full design.

## Outcome contracts and typed Choice

- Choice routes now declare an independently typed literal `output` with `schema` and `value`. Publication resolves and pins named schemas, validates each literal and checks each consumer against its selected outcome.
- `ports.ACTIVITY.OUTCOME` addresses a specific output. Required property paths can follow that address. Binding discovery exposes only guaranteed outcomes on the applicable execution path. Whole-activity Choice bindings are rejected because they have no single result contract.
- Contracts discovery exposes an `outputPorts` map. Existing single-output activities expose the same outcome addresses as views of their authoritative result. No second mutable copy of the output was added.
- Human Choice responses submit stable option IDs. Persisted questions retain those IDs; labels come from the pinned workflow revision through `optionDescriptors`. The web client renders labels while submitting IDs.
- The property inspector exposes each option's schema and typed literal editor. Changing a schema does not silently convert the value. An explicit initialise action supplies a default for the selected type when desired.
- Failure now has required `code` and safe `message`, with optional `evidence` containing `runId` and `visitId`. It remains closed and has no arbitrary details or retryability field. Evidence lookup authority is unchanged.
- [choice-ports.json](../examples/typed-workflows/choice-ports.json) is an editable reference. The count option supplies Integer 42 to an assignment. The skip option supplies Null and explicitly returns Integer 0 under the current single-result workflow boundary.

## Qualification executed

- Solution build succeeded before the final small validation guard change; the subsequent .NET test build compiled that change and passed all **68 tests**.
- `tests/workflow_authoring.py` passed, including the new independent-option workflow, rejection of a label as an option ID, incompatible-path rejection, and forced server restart while a Choice was suspended. Recovery delivered the original Integer value.
- Two JavaScript graph tests passed, including preservation of option IDs, integer/null values and contracts through serialization.
- Go web tests passed, and the updated web executable built successfully.
- The existing Chromium browser journey passed with additional Choice controls coverage: configure Integer and Null options without raw JSON, explicitly initialise Null, rename a label, save/reload, preserve the activity ID and values, and receive authoritative incompatible-terminal-contract findings.
- Whitespace checks passed. Build warnings report that NuGet vulnerability metadata could not refresh its read-only cache; no vulnerability assessment is claimed.

Local logs: `/tmp/xin-port-tests-final.log`, `/tmp/xin-port-authoring.log`, `/tmp/xin-port-web-tests.log`, `/tmp/xin-port-browser.log`. Go tests completed successfully through the command runner. These are local qualification results, not hosted release CI or the full packaged x64/ARM64 suite. The browser's incidental RSS observations are not a controlled performance comparison.

## Remaining implementation

The historical representation and execution branches are still present. They must be removed and templates remade, without migration machinery, as agreed. Explicit Input/Return were added in the second increment, and independently typed callable outcomes and Call Workflow/Inference projections in the third. Universal adoption by all templates and removal of the transitional single-output boundary remain outstanding.

Native token Merge/Join projection and bounded acyclic region validation are implemented in the fourth increment. The fifth increment moves explicit acyclic run values into native Elsa checkpoints. The sixth implements callable Loop bodies with fresh child scopes and explicit carried state; inline cyclic regions remain unsupported.

The sixth increment implements best-effort cancellation subscriptions, native latches, Race winner selection and explicit settlement. It does not promise pre-emptive interruption of running foreground requests. The fourth increment selects token mode per explicit published revision; earlier representations retain counter mode. No custom dependency scheduler was added.

Construct Object/Array, separate Format text, Convert and Fallback activities are implemented in the fifth increment. The sixth increment adds the three-relationship canvas. Universal template replacement and remaining security qualification are still incomplete. This increment intentionally does not claim that the settled architecture is complete or release-ready.


## Second increment: explicit boundaries

Added native WorkflowBlock-based `Workflow Input` and `Return` activities. Their schemas come from the public callable contract; no public contract is inferred by editing a Return. The new template creates the unique Input automatically and binds its result into Return. The existing invocation protocol still has one `done` output contract. This increment does not implement the planned named terminal outcome catalogue or universal adoption by older templates.

Publication enforces one Input at entry, no re-entry into Input, at least one Return, terminal paths through Return, fixed Return completion and contract-compatible values. Alternative Returns can implement the same public contract. The existing parallel-path analysis rejects Returns reached while another branch can remain active.

Runtime Return checks Elsa's scheduler, live execution contexts and bookmarks without scheduling or cancelling anything. It also consults existing cancellation, side-effect uncertainty and child-execution state. Existing SetReply records enforce the single-reply invariant. The new child settlement query distinguishes completed/failed/cancelled children from queued/running or interrupted/uncertain descendants. A native terminal context alone is not treated as proof that an external effect settled.

[explicit-boundary.json](../examples/typed-workflows/explicit-boundary.json) demonstrates a durable question between Input and Return. The browser template and inspector support the same design without raw JSON. Contract editing remains separate from Return value editing.

Executed qualification includes primitive, null, object and array admission/return, JSON-looking strings, invocation through Call Workflow, and a parent/child restart while the child waits for human input. The persisted question and original admitted value are retained. Browser qualification creates, publishes and runs the explicit boundary template and verifies that adding another Input selects the existing node. Graph tests verify that removing Return does not modify the public contract.

The runtime guard has been exercised on successful sequential and resumed-child paths. Publication rejects the tested unsafe parallel Return. Exhaustive native race/cancellation guard coverage, real external side-effect cancellation and hard-crash windows during terminal commit are not claimed. Token scheduling, native occurrence memory and the cancellation machinery remain outstanding.


Second-increment results: **76 .NET tests**, three JavaScript graph tests, Go web tests, the workflow authoring/restart suite, the existing callable invocation/recovery/uncertainty suite and the Chromium authoring journey passed. Logs are `/tmp/xin-boundary-tests-final.log`, `/tmp/xin-boundary-authoring-final.log`, `/tmp/xin-boundary-invocations.log` and `/tmp/xin-boundary-browser.log`. The existing invocation suite includes Call Workflow, Inference, Agent, cancellation/uncertainty, parallel invocation and delivery crash checks. Those regression results do not qualify the unimplemented named-outcome or cancellation-subscription design.


## Third increment: named terminal outcomes and callable ports

Implemented an independently declared `CallableContract.Outcomes` catalogue, selected by `WorkflowRow.Outcome` on Return. The named form uses the existing shared schema compiler, local/global reference pinning and publication pipeline. It does not require a common result type or union. The Input/Return template now creates a named String `done` outcome. Return remains independent of public contract editing.

Call Workflow and Inference project each child outcome into a stable typed port. Inference uses an explicit per-binding assignment ID; port identity combines that ID and the child outcome ID. Deterministic calls use the activity ID as their assignment identity. Discovery returns `declaredOutcomes` and `outputPorts`; no common output schema is advertised for independent outcomes. The model's direct response has its own `response` port. Inference remains one request with at most one child invocation; no synthesis turn was added. Dynamic selection may narrow the configured callable set without changing its public ports.

Runtime decoding validates the logical value against the selected child's pinned outcome schema. The existing durable reply receipt now records the outcome independently of the result and rejects attempts to change the selected outcome or Return visit. Run and child receipt APIs expose the selected ID. Agent receives a JSON `{outcome,value}` result using the original model call ID. Application rejection outcomes complete successfully; faults and cancellation/uncertainty retain their established handling.

The inspector provides public outcome labels and schema controls, Return outcome selection and typed value editing, and callable port discovery/addition. Obsolete ports are explicitly identified for removal instead of silently discarding connections. Clicking the currently selected canvas activity now reopens its inspector after editing the public contract. [named-outcomes.json](../examples/typed-workflows/named-outcomes.json) is an editable example with Object, String, Null and application-rejection outcomes.

### Executed qualification

- **84 .NET tests passed**, including new independent Return contracts, local-schema pinning, stable port identity, primitive/Object/Null decoding, JSON-looking string envelopes, unknown outcome rejection and idempotent terminal receipts.
- `tests/workflow_outcomes.py` passed against a real fixture AI host. Call Workflow and Inference each delivered Object, JSON-looking String, Null and application-rejection values through their selected ports. Inference's Boolean direct-response contract did not restrict those callable outputs. An empty dynamic tool subset returned through the direct response port and admitted no child.
- Publication rejected an incompatible Return value and a reference to another outcome's unavailable value. An Agent suspended during its child's Choice; after publishing a new child revision and killing/restarting the host, the original question, revision, outcome and string value were retained. The fixture model consumed the result associated with its original call ID.
- Existing workflow authoring and callable invocation suites passed. The latter retains Inference/Agent/direct-call recovery, cancellation, uncertain-child, interrupted-delivery, parallel invocation and scoped-denial coverage.
- Three JavaScript graph tests and Go web tests passed. Chromium authored and ran the named Input/Return template, edited independent outcome contracts, and authored/published an Inference with response and projected callable ports entirely through the inspector. Existing Choice, dynamic-configuration, tool and human-interaction journeys also passed.
- AI and core service builds succeeded. JavaScript syntax, whitespace and .NET formatting checks passed. NuGet retained warnings that its vulnerability metadata cache was read-only; no vulnerability assessment is claimed.

Logs: `/tmp/xin-named-tests-final.log`, `/tmp/xin-named-outcomes.log`, `/tmp/xin-named-authoring.log`, `/tmp/xin-named-invocations.log`, `/tmp/xin-named-browser.log`, `/tmp/xin-named-web-tests.log`, `/tmp/xin-named-graph.log`. The new outcome suite is included in `scripts/qualify.sh`. These results do not claim the complete packaged x64/ARM64 suite, production provider behaviour, exhaustive crash windows or a new controlled performance measurement.

### Current limits and next work

The generic Invoke Tool descriptor still represents one output and does not advertise named-outcome workflows. They are available through Call Workflow and explicit Agent/Inference assignment. One assignment per callable binding is supported. Retaining an assignment ID across an explicit callable revision update preserves matching outcome IDs; the inspector currently adds/removes selections, rather than providing a dedicated revision-replacement operation. Removing/re-adding an assignment creates a new ID and leaves obsolete routes visible for correction.

Single-output and historical execution paths still exist while the remaining templates and adapters are replaced; no migration machinery was added. Native token-based execution, explicit Merge/Join authoring, occurrence-scoped presence and resource authority, first-class cancellation, lexical loop scopes, explicit aggregation and the final three-relationship canvas remain unfinished. Named outcome values still use the existing authoritative block-value store, so this increment does not establish the future loop-occurrence lifetime guarantees. No scheduler, separate diagnostic service or duplicate mutable value store was introduced.

## Fourth increment: explicit native scheduling

Added ordinary Merge and Join catalogue activities and a pinned `scheduling: "explicit"` authoring contract. New Input/Return and Parallel questions templates use it. Explicit graphs require typed boundaries and currently support acyclic structured fork/join regions. The compiler emits native `Cascade` metadata for alternative convergence and ordinary activities, and native `Merge` metadata for strict Join. Imported metadata must match the public contract, so an imported definition cannot silently substitute Race or another merge mode.

[FlowchartExecution.cs](../src/Xin.Agent.Elsa/FlowchartExecution.cs) is a small native configuration adapter: it sets Elsa's execution-context mode from the immutable workflow revision. It owns no queues, dependency contributions, runtime readiness or waiting state. Elsa persists the selected mode and owns branch activation, Join synchronisation and bookmarks. Graphs without the explicit scheduling declaration retain their counter mode during the remaining historical-path cleanup; no process-wide static mode changes or migration machinery were added.

The existing publication availability analysis now recognises only explicit Join as a parallel synchronisation point in this mode. It requires every branch of the applicable Parallel to reach the Join with one contribution. It rejects parallel contributions entering Merge, conditional alternatives entering strict Join without an intervening Merge, implicit multi-predecessor activation, unsafe Return, incompatible/unavailable values and concurrent variable access. A bounded topological pass rejects cycles before data-flow analysis. Runtime completion permits multiple outcomes only for Parallel, which must activate its configured branches.

An integration failure exposed the old adapter's synthetic `unhandled` outcome leaving a strict token Join suspended forever. Explicit workflows now propagate an unhandled activity failure into native fault handling. Connected failure routes remain normal recoverable execution paths. Existing dispatcher fault/uncertainty checks, question invalidation, child cancellation and side-effect evidence continue to apply; failure does not imply safe retry.

The editor exposes Merge/Join through the ordinary descriptor-driven palette, explains their different semantics, and offers explicit scheduling in Contract for earlier boundary drafts. The new Parallel questions template demonstrates two independent human inputs, Join and Return without manual JSON. [parallel-join.json](../examples/typed-workflows/parallel-join.json) returns a structured pair through existing typed object construction.

### Executed qualification

- **89 .NET tests passed**. New tests verify native metadata round-trip and tamper rejection, both-input availability after Join, alternative-path availability, invalid convergence, cycle rejection and premature Return.
- `tests/workflow_scheduling.py` passed on the real AI fixture host. It checks both human-response orders, a hard process restart after the first contribution, persisted native `Flowchart:ExecutionMode = TokenBased`, unchanged remaining question, and exactly one Join and Return. Additional cases cover conditional convergence within a parallel branch, nested Parallel/Join, recovered conversion failure, unhandled failure and whole-run cancellation.
- Scope checks read the actual persisted resource scopes: a branch cannot widen an enclosing restriction, and Join and its continuation retain the intersection of both branches after restart. This is acyclic propagation qualification, not loop-scope qualification.
- Named-outcome qualification passed with explicit scheduling, including Call Workflow, Inference, Agent suspension/restart, independent results and revision pinning. Existing authoring and invocation regression suites passed, including interrupted delivery, uncertain children, scoped denial and cancellation.
- Four JavaScript graph tests and Go web tests passed. Chromium authored/published explicit Input/Return and projected Inference ports, then ran the Parallel questions template through both human responses and observed the combined result only after both submissions. Existing browser journeys also passed.
- AI and core service builds and whitespace checks passed. NuGet still reported its read-only vulnerability metadata cache; this is not a vulnerability assessment.

Logs: `/tmp/xin-scheduling-tests-final.log`, `/tmp/xin-scheduling-integration.log`, `/tmp/xin-scheduling-outcomes.log`, `/tmp/xin-scheduling-authoring.log`, `/tmp/xin-scheduling-invocations.log`, `/tmp/xin-scheduling-browser.log`, `/tmp/xin-scheduling-graph.log`. The new suite is part of `scripts/qualify.sh`.

### Remaining scope

Loops remain unavailable in explicit mode until occurrence-scoped native values, presence and resource authority are implemented. The current activity-keyed run store is safe only under the admitted acyclic activation structure; it must not be used to imply loop-occurrence isolation. Some partial/overlapping join graphs are conservatively rejected: authors can use nested Parallel/Join regions instead. Native cancellation subscriptions, Race, explicit settlement, loop-local variables and removal of the old value/representation paths remain unfinished. Aggregation/formatting activities and the final execution/data/cancellation canvas also remain outstanding.

No complete packaged x64/ARM64 run, new controlled performance measurement, production-provider cancellation, unrestricted custom native scheduling or exhaustive fault/crash-window qualification is claimed. The browser run preceded the final unhandled-fault adapter correction; the real-host scheduling suite verifies that correction separately.

## Fifth increment: deterministic data activities and native run checkpoints

Implemented Construct Object, Construct Array, Format text, Convert and Fallback as separate ordinary activities. They use the existing shared schema compiler, binding availability analysis, literal/reference/template/conversion operations and runtime contract validation. They add no scheduling logic. Array bindings declare ordered items; the inspector supports item addition, removal and reordering. Object properties remain individually typed. Explicit optional construction bindings omit absent contributions and preserve present nulls; required inputs cannot use omission.

Explicit acyclic graphs now store logical run values in Elsa's durable workflow properties, with key presence distinguishing initialization. Port addresses are derived from one stored value and its selected outcomes. Xin's SQLite ledger still owns transactional session staging, immutable admitted input, resource scopes, evidence and child receipts. Ordinary outputs, run variables and routed input copies are no longer written to `block_values` in this mode. The existing serialization adapter remains at the old binding/configuration method signatures; it preserves JSON types but is not the final native typed-input projection.

Workflow-bound callable arguments are resolved after dynamic tool subset selection and frozen before the activity's first model turn. The configured row is checkpointed natively. Excluded tools are not evaluated, and restoring the configured row does not re-read mutable source values. Child admission still validates the complete input and rejects model attempts to supply workflow-owned fields.

The workflow-creation form no longer has provider/model controls. These remain on Agent/Inference activities. The existing browser conversation journey now configures its Agent there. The new construction journey creates an Integer array and Format text activity, connects their execution paths and typed bindings, publishes and runs the workflow without editing JSON.

Broader qualification uncovered two omissions from earlier increments: the delivery-crash adapter had not forwarded `HasUnsettledChildren`, and adding `Run.Outcome` shifted external-operation positional columns. The adapter now forwards the method. External polling reads named aliases; dispatch reads the prompt by name. A regression test covers the external-operation projection. These repairs preserve the existing remote-operation protocol and security coverage.

### Remaining work — not complete

This is **not completion of the approved implementation plan**. Explicit Loop with lexical value/authority scopes, first-class cancellation sources/subscriptions and durable Race settlement, the final execution/data/cancellation canvas, universal template adoption and removal of historical untyped execution remain outstanding. Current explicit graphs remain acyclic. No loop lifetime guarantee, cancellation capability or background concurrency is inferred from native run storage.

The native background mechanism is a candidate for selective cancellation of running activities; source inspection identified its detached checkpoint/resume boundary. It has not been integrated or qualified with Xin's external side-effect receipts. See the investigation document for the exact gap. This is unfinished engineering work, not a claim that Elsa cannot support the requirement.

### Qualification executed for the fifth increment

- **100 .NET tests passed in Debug and Release**, including ordered construction, incompatible array items and bounds, missing/null/false/zero distinction, explicit optional omission, required-property rejection, trusted-argument freezing after dynamic subset selection, and external-polling column integrity.
- The real-host construction suite passed, including a hard restart after a run-variable increment and array construction. It inspects Elsa's persisted values and verifies that Xin's block-value table has no mutable copy of those outputs or run variables. Optional missing, present null and present string inputs, plus Fallback, were exercised end to end.
- Scheduling, named callable outcomes, authoring and invocation suites passed, including Join suspension/restart, Agent child suspension, pinned revisions, failed outcomes, cancellation, uncertain children and interrupted receipt delivery.
- Go tests, **five** JavaScript graph tests and the Chromium journey passed. Browser checks included new-workflow creation without provider/model fields and ordinary array/format authoring and execution without JSON manipulation.
- The framework qualification built Debug/Release and published x64/ARM64 hosts; native Elsa persistence and Agent Framework probes passed. Both service smoke profiles, provider session smoke, module authoring, administration and registered-tool journeys passed. The complete driver initially stopped at the regressions described above; failed stages and subsequent stages were rerun after repair. This is not a claim of one uninterrupted final `qualify.sh` invocation.
- x64/ARM64 packages and checksums were produced successfully. Native x64 installer, upgrade, service lifecycle and state-preservation checks passed. The native user-systemd sandbox test passed. ARM64 was cross-published/packaged, not executed on ARM hardware.
- .NET formatting verification and whitespace checks passed. The full initial release test run preceded the final factoring of trusted-argument resolution into Core; the final Debug and Release unit runs each passed 100 tests, and package builds include that factoring.

Logs: `/tmp/xin-values-tests-final.log`, `/tmp/xin-values-release-tests.log`, `/tmp/xin-values-construction-final.log`, `/tmp/xin-values-scheduling.log`, `/tmp/xin-values-outcomes.log`, `/tmp/xin-values-authoring.log`, `/tmp/xin-values-invocation.log`, `/tmp/xin-values-browser.log`, `/tmp/xin-values-qualification.log`, `/tmp/xin-values-tools.log`, `/tmp/xin-values-package.log`, `/tmp/xin-values-install.log`, `/tmp/xin-values-systemd.log`, `/tmp/xin-values-format-verify.log`.

### Local measurements

[Raw measurements](benchmarks/workflow-values-x64.json) were collected by `tests/workflow_values_benchmark.py` on the Linux x64 Debug AI fixture host after other qualification jobs finished. Three fresh-state readiness samples were 928–978 ms, with 124,824–125,172 KiB RSS. Thirty warm validation samples had a 1.56 ms median; binding discovery had a 1.81 ms median. Ten complete construction-workflow samples, including client polling, had a 103.37 ms median and a 52.23–104.95 ms range.

Readiness and completion are sampled at 50 ms intervals. These are absolute local observations, not a controlled paired comparison to the earlier candidate or a measurement of tool overhead. No statistically significant performance improvement/regression, production-provider behaviour, native ARM64 performance or unimplemented Loop/Race behaviour is claimed.

## Sixth increment: best-effort cancellation, callable loops and relationship views

Implemented explicit `cancellationSources` referencing stable Cancel/Race activity IDs. Sources are scoped to the pinned invocation, latched in native Elsa state, and observed before dispatch by later activations. Native context cancellation removes scheduled work/bookmarks; Xin closes the associated questions and requests cancellation of children admitted by that exact visit. No unrelated activity is selected by graph ancestry. Multiple subscriptions request cancellation when any source signals.

Race now projects independently typed producer outcomes and persists one winner. It uses native Cascade activation, not the ancestor-cancelling native Race mode. Wait for settlement uses native bookmarks and the existing dispatcher/child receipts to await invocation-wide settlement. Return still checks live work and ambiguity. Cancelled paths cannot supply strict Join tokens; publication rejects that unsafe combination. Failure of a Loop body follows an explicitly connected failure route or faults; it does not silently complete an unhandled route.

Cancellation is best effort as requested. In particular, the adapter does not pre-empt a foreground request while Elsa awaits it, cannot undo an external side effect, and does not infer safe retry or settlement from a request. No general linked .NET token registry or separate cancellation database was introduced. The new checkpoint and receipt transitions have restart coverage, but exhaustive instruction-level hard-crash windows and production external-process cancellation remain unqualified.

Loop uses native Elsa While with a pinned callable body. Its repeat outcome carries the next typed input; other body outcomes project independently. Each iteration is a fresh child invocation with native identity, isolated run values/cancellation latches and fresh local restrictions under the admitted parent authority. The runtime stores the configured Loop row in native properties so resumed children retain configuration. It rejects tampering with its private While/body/expression projection. This implements callable iteration boundaries, not an inline nested-region editor.

The canvas defaults to execution flow and offers Typed data and Cancellation views. Direct data references and object property inputs use the canonical binding fields; subscriptions use the same canonical array as the inspector. Drawing an incompatible or unavailable data edge is rejected using server discovery. Occupied scalar inputs cannot be overwritten by another edge. More complex expressions remain inspector-authored. These views do not introduce a second serialized graph.

Editable references: [best-effort-race.json](../examples/typed-workflows/best-effort-race.json) races String/Integer human answers with explicit subscriptions and settlement. [counter-iteration.json](../examples/typed-workflows/counter-iteration.json) is the callable counter body: publish it, select its exact revision in a Loop, choose `repeat`, bind an Integer initial value, and connect the projected `done` outcome to Return. Tests construct and publish the parent through the same public contracts.

Executed focused qualification:

- **105 .NET tests** passed, including source-authority rejection, independently typed Race ports, cyclic contract-discovery bounds and immutable native Loop projection.
- **Six JavaScript graph tests**, Go tests and the expanded Chromium journey passed. Browser checks switch relationship views, draw a cancellation subscription and verify the inspector sees the same configuration.
- Real-host cancellation qualification passed: both typed winners, restart before selection, loser response rejection, exactly one signal, persistent late-subscriber latch, unrelated human work, and cancellation/settlement of a bookmarked callable child after parent restart.
- Native Loop qualification passed for sequential and parallel/Join bodies across restart and a newly published body revision. Three iterations retain the original body revision and carry only the explicit Integer state. A route restriction in iteration one does not accumulate into subsequent child scopes; effective scopes remain capped by admission.

Logs: `/tmp/xin-final-tests2.log` (104 tests), `/tmp/xin-loop-unit.log` (105), `/tmp/xin-final-browser3.log`, `/tmp/xin-final-go.log`, `/tmp/xin-final-cancel.log`, `/tmp/xin-loop-authority2.log`. The full current driver result is recorded separately below when complete. Earlier package/performance results above must not be read as qualification of this increment.

### Work still incomplete

The typed-only/universal-callable cutover is **not complete**. Historical native definitions, string execution adapters, older editor templates and administrative test workflows still need coordinated replacement/removal. No migration has been added. Optional direct alternative-source bindings and stable individually configurable array input identities also remain incomplete; the current graph projects ordinary references and object properties. Inline loop regions, enclosing cancellation-source subscriptions across callable boundaries, exhaustive crash windows and unrestricted cancellation of live external processes are not claimed.

### Final qualification of this increment

The complete `scripts/qualify.sh` driver exited successfully (log `/tmp/xin-final-qualification.log`): Debug/Release builds, native framework probes, x64/ARM64 cross-publishing, both service smoke profiles, all workflow suites including cancellation/Loop, provider sessions, module registration, formatting verification, administration, registered tools, package checksums, native x64 installer/lifecycle and native systemd sandbox. ARM64 packages were built, not executed on ARM hardware. The driver began with 104 tests; after adding the Loop projection test, final independent Debug and Release runs each passed **105 tests**. The final authority-specific Loop assertions also passed separately after the driver had run its earlier Loop fixture.

The browser, Go and six graph tests passed separately as described above. No end-to-end browser authoring of a Loop body and parent is claimed. No claim is made that the still-present historical representation has been removed.

A fresh local measurement after qualification ([raw samples](benchmarks/workflow-cancellation-loops-x64.json)) recorded 980–991 ms readiness and 125,060–125,396 KiB RSS. Warm validation median was 1.50 ms, binding discovery 1.86 ms and construction-workflow completion including polling 102.97 ms. These are Debug fixture-host measurements with 50 ms polling, not paired performance experiments or direct Race/Loop throughput measurements. The small differences from the prior sample do not establish a statistically significant regression or improvement.
