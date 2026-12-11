# Typed workflows and shared contracts

Every workflow declares `data.version = 2`, `scheduling = "explicit"`, a schema input and named typed terminal outcomes. Variable declarations, activity inputs and terminal returns travel with the graph. The wire representation uses JSON values and a bounded subset of JSON Schema. JSON strings retain their spelling and type, including strings such as `"1"` and `"false"`.

## Contracts and compatibility

| Type or feature | Supported contract |
|---|---|
| Primitives | string, boolean, integer, number, null |
| Nullable | A two-element type array containing one base type and null |
| Number | Inclusive minimum and maximum. Absolute value at most 9,007,199,254,740,991. Values must survive both exact decimal decoding and a shortest decimal representation round trip through binary64. |
| Integer | A numeric value with no fractional part. Integer contracts can widen to number. |
| String | maxLength in Unicode scalar values, up to 8,192 |
| Array | A single items schema, optional maxItems up to 256 |
| Object | Up to 64 named properties, required property list, boolean additionalProperties (defaults to true) |
| Enumeration | 1–64 distinct values validated against the enclosing type |
| Metadata | description |
| Reference | A schema containing only a qualified $ref |

Unknown keywords are errors. The subset excludes patterns, formats, arbitrary unions, recursive types, external documents and array indexing. Represent a date or a timestamp as a string with a description. Identifiers use ASCII letters, digits, hyphens and underscores, at most 64 characters. Schema compilation limits the graph to depth 12, 256 visits and 128 KiB of cumulative schema text. Validation limits each value to 16 KiB. Individual execution and protocol boundaries impose smaller limits, including 8 KiB tool payloads. The resolved schema cache holds up to 128 small immutable documents.

Assignment is directional. Every source enum member must satisfy the destination. Other source contracts must guarantee destination nullability, type and supported bounds. Arrays check their item contracts. Objects must guarantee every required destination property, type-check overlapping optional properties and respect closed-object restrictions. An open source cannot safely satisfy a closed destination. Independently named objects can therefore compose. The server rejects cases it cannot establish statically. Parsing JSON into a target contract provides an explicit runtime check.

## Variables, expressions and operations

A variable has a stable name, scope, schema, optional initialValue, displayName and description. A missing initialValue means uninitialised. An explicit null is an initial value and requires a nullable schema. Run defaults apply per run. Session defaults apply when the variable has no persisted value. A session keeps its workflow revision. A child can receive selected session data through its callable input. The approval example binds the parent session flag to a callable argument. The model supplies the operation description.

| Binding kind | Example and result |
|---|---|
| literal | `{"kind":"literal","value":1}` yields an integer |
| reference | `{"kind":"reference","source":"ports.build.done.success"}` yields the declared property value |
| template | `{"kind":"template","value":"Attempt {{vars.count}}"}` yields text |
| object | A properties map supplies one binding per constructed field |
| convert | A from binding and a to operation select the conversion |
| has | Test whether the source object contains the named property. A present null returns true. |
| safe | Read the named property. A null parent, absent property or null field produces an explicit JSON null. |
| require | Read the named property. A null parent, absent property or null field fails the activity. |
| coalesce | Read the named property, resolving the fallback binding only for a null parent, absent property or null field. |

References select a specific output with `ports.ACTIVITY.PORT`, required nested properties, `vars.NAME`, or `vars.session.NAME`. Workflow Input exposes the admitted callable value on its done port. Reading an optional property directly requires a guarantee of presence. Authors can pass its enclosing object intact. Object construction can omit optional fields. Field omission and an explicit JSON null retain different meanings.

All declared variables support set. Non-null, initialised numeric variables also support add. The runtime checks the sum against the numeric domain and the variable contract. Condition supports scalar equals and numeric greater/atLeast. Conditions and confirmations produce Boolean data independently of their execution routes. The validator checks references on incoming branches and across loops and rejects conflicting concurrent variable access in parallel arms.

Explicit integer and number conversions accept JSON numeric text independent of locale. To convert a number to integer, choose exact, floor, ceiling or truncate. The exact policy fails on a fraction. The parse-json conversion decodes text and validates the destination. The json-text conversion formats a JSON value, including quotes for a string. Invalid conversions fail the activity. Interpolating an object into a text template explicitly requests JSON text.

## Catalogue and revision lifetime

Use `{"$ref":"local:Finding"}`, `{"$ref":"global:ReviewResult"}`, or an exact revision such as `{"$ref":"global:ReviewResult@2"}`. Local definitions live in the workflow's localTypes map. Only the server catalogue supplies global definitions. Resolution performs no network or filesystem lookup from a reference. A workflow may contain up to 32 local definitions and 32 variable declarations. The global catalogue admits up to 256 revisions and 1 MiB of catalogue data.

Publishing or registering resolves the transitive schemas and records the referenced global revisions. Published native definitions, tool snapshots and exposed callable contracts include resolved schema material. A draft using the latest alias can see a new revision at its next check or publication. A running or suspended workflow retains its original revision. A changed or unavailable pinned executable resource can make a workflow unavailable. Retirement removes the latest alias while preserving exact revisions. Export produces a portable, resolved definition.

```sh
xin-agent types validate examples/typed-workflows/review-result.json
xin-agent types register examples/typed-workflows/review-result.json
xin-agent types show ReviewResult
xin-agent types export ReviewResult 1
xin-agent types dependencies ReviewResult
xin-agent tools register examples/typed-workflows/review-tool
```

Register another definition under the same ID to create a revision. Use `types retire ID` to retire the current revision. Offline `types remove ID` checks that the type is retired and checks dependencies in types, drafts, published revisions and tool snapshots. Use the running server's operator API for changes that should take effect immediately. Local CLI catalogue writes are loaded at startup. Type availability confers no resource grant.

## Execution and integration

The original graph stored text, operands and routed values as strings. The original variable lookup and template expansion returned strings, and arithmetic parsed those strings. Callable workflows and tools already shared the compact CallValue contract. Version 2 extends that contract with a schema form. Existing manifests retain their compact form. For example, a package can declare `[output]`, `type = "schema"` and `contract = { "$ref" = "global:ReviewResult" }`. References work inside an inline schema as well. The executable receives ordinary JSON through the existing tool protocol.

Elsa continues to schedule native activities, route outcomes and persist bookmarks. Generic modules can implement ModuleActivity&lt;TInput,TResult&gt;. The registration adapter projects native contracts into public schema descriptors, and the activity exposes its typed result through an Elsa output. Existing static configuration inputs use the Elsa activity registry. Dynamic tool, callable and response contracts depend on the selected revision. Xin resolves the graph's public binding objects at the activity boundary because the same contracts must be understood by Go, executable tools and clients, and because authorisation, session state, path availability and idempotent updates depend on the durable Xin ledger.

Elsa persists authoritative run values and run variables in its native workflow checkpoint. Xin SQLite persists cross-run session variables, admission inputs and execution evidence; it does not maintain a second mutable run-value copy. Direct references preserve logical JSON types. Session mutation and its visit receipt are atomic. A restart reopens the pinned workflow and resolved declarations. Model or tool side effects, approval intents, child receipts and human bookmarks continue to use their existing accounting paths.

A tool input is checked before dispatch. Returned JSON is checked before it becomes workflow data. Callable inputs are checked at child admission and outputs at delivery. Managed Agent and Managed Inference can select an inline or named response schema. A provider advertising structured output receives a native JSON-schema response format. The completed response is validated even when the provider only supports text generation. Public results expose JSON values, including false and null. A failed execution has its own state independent of an application's result fields.

## Public API and authoring

The independent Go client uses the public API. Resources → Types supports catalogue search, revisions, definitions, dependencies, import, export and retirement. The workflow editor provides local types, declarations, structured field editors, a typed counter template and activity binding modes. Selecting a tool changes the displayed contract. The editor asks the server for source compatibility. The same checks apply when a non-browser client publishes a draft.

| Operation | Purpose |
|---|---|
| GET /v1/types or type/list | List all revisions and resolved schemas |
| POST /v1/types/{validate,register,retire} or type/{validate,register,retire} | Validate a portable definition, append a revision or retire an ID |
| GET /v1/types/{id}/dependencies or type/dependencies | Inspect dependencies as an operator |
| workflow/manage/list | Discover activity descriptors, resources and supported workflow data version |
| workflow/manage/contracts | Resolve activity input/output schema, configuration and execution outcomes for a draft |
| workflow/manage/bindings | List available sources and their compatibility at an activity, optionally after its execution |
| workflow/manage/check | Run authoritative publication checks on the saved draft |

Admissions use input.value validated against the workflow input contract. Text convenience input is admitted only as an ordinary String value. Clients saving an existing typed draft must advertise dataVersion 2. Unknown workflow fields are rejected by the server's strict deserializer. Refer to the machine-readable [REST contract](openapi.json) and [RPC contract](rpc.schema.json).

## Development reset and examples

Only typed data version 2 with explicit scheduling and named callable outcomes is supported. Historical untyped execution, single-output callable contracts, route-value transport, session model overrides and migration tooling have been removed. Reset obsolete development databases (both Xin and Elsa state) before starting this build; preserve source-controlled workflows, tools and server configuration. Xin schema versions 1–3 are rejected, rather than silently migrated to version 4. Resetting execution state discards development runs, sessions and pending interactions.

The [examples directory](../examples/typed-workflows) contains editable authoring documents. Import them through the workflow editor or workflow/manage/save, check and publish. Publish referenced loop bodies and callable workflows first, then select their exact revisions in the parent. Global types and external tools must be registered before publishing their consumers. Built-in templates follow the same typed public validation and publication mechanisms.

## Workflow boundaries

### Explicit Workflow Input and Return

The `Workflow Input and Return` template creates one Workflow Input and one Return, connected through the independently declared schema-based callable contract. Input emits the admitted value at `ports.ACTIVITY.done`; object properties are accessible through the existing typed property bindings. The Input cannot be duplicated or removed through the editor and publication rejects any second entry or route back into Input.

Return consumes a typed `value` binding and completes its selected declared terminal outcome. It does not edit the public contract. Multiple mutually exclusive Returns may implement that same contract. Explicit-boundary workflows must route all terminal paths through Return. Publication rejects Return within an unsynchronised parallel branch; runtime checks native queued/running work and bookmarks plus existing child and uncertainty evidence. A cancellation request is not sufficient for successful completion. Return neither waits for outstanding work nor cancels it.

All built-ins and editor templates use these explicit boundaries. The public contract is independent of Return implementation.


### Named terminal outcomes and callable projections

The public contract declares `callable.input` and `callable.outcomes`, without `callable.output` or `data.result`. Each outcome has a stable `id`, editable `label` and shared `schema`. Between one and sixteen outcomes may be declared. Definitions and named references are resolved and pinned with the workflow revision. `Return.outcome` selects the outcome ID and its `value` binding must satisfy that outcome's schema. Changing Return does not create or modify public outcomes.

For example:

```json
{
  "description": "Review a proposal",
  "input": {"type": "schema", "contract": {"type": "string"}},
  "outcomes": [
    {"id": "clarify", "label": "Clarification required", "schema": {"type": "string"}},
    {"id": "absent", "label": "Not found", "schema": {"type": "null"}}
  ],
  "grants": []
}
```

Call Workflow projects each selected child's outcome as an independently typed port. Intelligent Dispatch uses `toolAssignmentIds`, a map from each configured pinned callable binding to a stable assignment ID. Each assigned child's terminal outcome has a separate port. Dispatch requires exactly one callable selection from one model request; zero or multiple selections fail before child admission. There is no free-text response port and no extra model turn after child completion. Dynamic tool selection may narrow the configured set, but cannot introduce another callable or change its declared ports.

Use `workflow/manage/contracts` → `declaredOutcomes` to obtain port IDs, labels and schemas. IDs are deterministic SHA-256 encodings of the assignment/outcome ID tuple (the activity ID serves as the assignment for deterministic calls). Consumers should obtain them through discovery rather than derive them from labels. Retain the assignment ID when deliberately updating its pinned callable revision. Removed outcomes and incompatible changed contracts invalidate affected connections. The editor flags obsolete routes and adds missing ports on explicit author action; it does not silently delete consumers. The current map permits one assignment per callable binding on an activity.

Typed bindings use `ports.ACTIVITY.PORT`, with execution routes selecting the same port ID. The value is available only on that outcome's execution path; a whole-activity binding is rejected for independent outcomes.

Run responses and child invocation receipts expose `outcome` independently of `result`/`output`. The existing atomic reply receipt stores the terminal outcome, rejects competing Return visits or outcome changes, and supports duplicate delivery of the same selection. Child result validation uses that exact outcome and its pinned schema. Null remains JSON null, and JSON-looking strings remain strings.

Managed Agent continues its iterative model loop and receives a logical `{ "outcome": "clarify", "value": "[1,2]" }` result, associated with the original model call ID. Deterministic calls and Intelligent Dispatch expose the value directly on the selected port; authors do not unpack an envelope. An application outcome called rejected/absent is a completed invocation. Execution faults, cancellation and uncertainty retain their separate handling.

The named form is available through Call Workflow and assigned Managed Agent, Custom Agent and Intelligent Dispatch callables. Generic Invoke Tool still has a single-output descriptor and therefore does not advertise named-outcome workflows; use Call Workflow for these. Intelligent Dispatch uses stable assignment IDs and independent outcome projection; there is no transitional single-output workflow contract.

The Contract inspector edits outcomes independently; Return selects one and shows the corresponding typed binding editor. The Input/Return template starts with a String input and named String `done` outcome. [named-outcomes.json](../examples/typed-workflows/named-outcomes.json) demonstrates Object, String and Null outcomes selected through an ordinary Choice.

### Explicit scheduling: Parallel, Merge and Join

New Input/Return and Parallel questions templates declare `scheduling: "explicit"`. This selects Elsa's native token-based flowchart execution for that published revision. `Parallel` activates its declared branches. `Merge` converges mutually exclusive alternatives; `Join` waits for all expected parallel contributions. Neither Merge nor Join resolves data dependencies or accepts a data input; their completion value is Null. Ordinary activities read their configured typed bindings only when execution reaches them.

Publication currently supports acyclic, structured fork/join regions. Parallel branches must all reach their corresponding Join, with one incoming contribution per branch. Converge conditional alternatives through Merge before entering Join. Multiple incoming activity predecessors require an explicit Merge or Join. Parallel paths entering Merge, alternatives entering strict Join, unavailable branch-specific data, premature Return, concurrent variable access and unstructured cycles are rejected. Some overlapping or partially synchronised fork shapes are conservatively rejected; nest Parallel/Join regions to make the expected contributors explicit.

Use the native callable Loop described below for repetition. Arbitrary back edges are rejected; each body invocation owns its value and authority occurrence.

The compiler pins native `Cascade` metadata for ordinary/alternative convergence and `Merge` metadata for strict Join. Import verifies the metadata against the public scheduling contract. A small execution-pipeline adapter selects the native mode on each workflow's own execution context; it does not change process-wide Elsa flags. The mode is persisted by Elsa and restored from the immutable revision. Definitions without explicit token scheduling are rejected.

Known operational failures propagate through ordinary completion; multi-outcome activities require an explicit operational continuation. Unexpected faults, interrupted work and uncertain effects retain their native lifecycle. Native path termination is not a strict Join contribution.

The **Parallel questions** template and [parallel-join.json](../examples/typed-workflows/parallel-join.json) demonstrate two human responses followed by strict Join and Return. Resource restrictions are intersected across the contributing paths, while Merge retains the selected path's restrictions. Data availability does not independently activate an activity.

## Deterministic construction and formatting activities

The catalogue now includes five separate activities:

| Activity | Input binding | Result contract |
|---|---|---|
| Construct Object | `kind: object`, individually bound `properties` | Object `responseSchema` |
| Construct Array | `kind: array`, ordered `items` bindings | Array `responseSchema` |
| Format text | `kind: template` | String |
| Convert | `kind: convert` | Declared `responseSchema` |
| Fallback | `kind: coalesce` | Declared `responseSchema` |

These activities consume data when their execution connection activates them. They do not wait for data or synchronise producers. Use Join before consuming parallel results. Required input availability and compatibility are checked by the same publication validator used for other activity bindings. Constructed values and conversion results are validated at runtime; invalid conversion can follow the ordinary `failed` outcome.

Array order is the declared `items` order, never producer completion order. Each item can be a literal, reference, construction or supported explicit conversion. The inspector supports adding, removing and reordering these inputs. Object construction lets authors include or omit optional properties. Omission does not insert null.

Within an optional object property or an array item, `{"kind":"optional","source":"ports.lookup.done","property":"summary"}` explicitly omits that contribution when the property is absent (including when the parent is null). A present null is retained and requires a nullable destination contract. This operation is rejected for required properties and standalone activity inputs. It differs from `safe`, which deliberately maps absence to null, and `coalesce`, which supplies a fallback for absent or null values. Array omission compacts the result while retaining the relative declared order of present items.

[construct-values.json](../examples/typed-workflows/construct-values.json) is an editable reference with an integer counter, explicit conversion, ordered array construction, a durable human question, text formatting and object construction. The result retains false, zero and null and omits the undeclared optional contribution.

## Native run-value memory

Explicit scheduling graphs store run variables and produced activity values in individually addressed native Elsa variables in the enclosing invocation flowchart. An empty internal slot means missing; a populated operational envelope distinguishes successful null, zero, false, empty text, Failure and Cancelled. Outcome IDs are stored separately from the logical value; binding lookup checks the selected outcome before reading its native slot. No complete run-value dictionary is constructed.

Xin retains immutable invocation input, transactional session staging, execution evidence, resource scopes and invocation receipts. Explicit graphs no longer write run variables, activity values or routed input copies into `block_values`. Session initialisation and successful-run commit retain their existing transaction semantics. Binding/configuration APIs resolve individual native values directly. Session and admission lookups do not materialise the entire persistence dictionary.

Trusted callable arguments are resolved once before a Managed Agent/Custom Agent/Intelligent Dispatch occurrence's first model request and persisted in its native configured-row checkpoint. Dynamic selection is applied first; excluded callables receive no binding configuration. Child admission retains the resulting arguments in its existing durable receipt. Model attempts to supply workflow-owned fields remain errors.

Loop bodies use a fresh child invocation per native iteration, which isolates values, cancellation latches and body-local resource restrictions. The enclosing invocation retains its admitted authority. All admitted graphs use this native run store.

## Best-effort cancellation and settlement

Explicitly scheduled workflows can configure `cancellationSources` on eligible activities. Each entry is the stable activity ID of a `Cancel` or `Race` source in the same pinned invocation. This is a configuration relationship, not a JSON data value or an authority grant. Sources may be referenced before they run. Duplicate, unknown, self and boundary subscriptions are rejected.

`Cancel` latches its signal in Elsa's persisted workflow state and requests cancellation only of subscribers. Suspended operations resume through native bookmarks to publish Cancelled after settlement. Associated human questions are invalidated; child cancellation follows the existing explicit parent-child dispatcher and receipt lifecycle. Activity contexts are not destroyed to simulate successful settlement. A later subscriber observes the latch before dispatch. Signals in a Loop body belong to that child invocation and cannot cancel another iteration.

Cancellation is **best effort**. Subscribed module, inference and tool operations use a native background child with a separate cooperative operation token. A subscription can interrupt a cooperative running operation while other branches progress. An operation that ignores cancellation must settle normally or remain unresolved. A completed operation stays completed. No retry, rollback, stopped-process guarantee or resolution of an uncertain side effect follows from a cancellation request.

`Race` accepts completions from at least two distinct producers, with one connected outcome per producer. It persists the first settled completion as winner and signals its subscriptions. A successful completion selects that producer's independently typed application port. Failure or Cancelled selects the operational continuation and preserves the original case; another successful participant does not implicitly recover it. Native Cascade can coalesce multiple arrivals in one activation; its scheduling producer identifies the first completion in that wave. Selection follows native scheduling order, not wall-clock timestamps. Later arrivals do not replace the winner. Race uses native Cascade activation, not Elsa's ancestor-cancelling Race merge mode.

Use `Wait for settlement` before Return after Race. This activity bookmarks until native work and child operations have settled. It does not infer success from a cancellation request; uncertainty and interrupted children prevent successful Return. Cooperatively cancelled operations publish Cancelled and emit normal native completion tokens, so strict Join can synchronise them. Native path termination remains distinct and must not be used to satisfy a Join contribution. Settlement is invocation-wide, so unrelated ongoing work is awaited rather than cancelled.

## Native callable Loop

`Loop` selects one pinned callable body, an initial typed `value`, and `repeatOutcome`. The repeat outcome must be assignable to the body's input contract. It supplies the next iteration's input; all other terminal outcomes become independently typed Loop output ports. There must be at least one terminal outcome besides repeat.

Elsa's native `While` and its structured body own repetition. Every iteration admits a fresh ordinary child invocation. Body outputs and workflow variables are therefore iteration-local; values cross iterations only through the explicit repeat payload. Session state retains its documented session lifetime. The same callable revision is used after restart and for all later iterations, even if a new body revision is published. The enclosing invocation's authority remains in force; body-local restrictions do not accumulate into unrelated next iterations. This design uses a callable body rather than an inline cyclic canvas region.

## Relationship canvas

The editor's Canvas relationships selector defaults to Execution and also offers Typed data and Cancellation. Data edges project direct `value` references and constructed object property bindings. Cancellation edges project the same `cancellationSources` edited in the inspector. There is no independently persisted Drawflow relationship graph. Data connections consult the server's availability and compatibility discovery before assignment; publication remains authoritative. Templates, conversions and deeper expression bindings remain editable in the typed inspector.


## Intrinsic operational propagation (.NET 11)

Authors still declare T. Internal `OperationalValue<T>` is a native C# union with a success wrapper, Failure and Cancelled cases. Public schemas, tool inputs and application outcomes remain ordinary typed values. Missing, successful null and unsuccessful cases are distinct.

Unsuccessful inputs bypass the substantive activity operation unless `recoveryInput` explicitly handles Failure. The recovery binding is checked against the ordinary input type and can reference `error.code`, `error.message` and optional evidence. Recovery does not acquire additional grants. Cancellation cannot be recovered by this mechanism. Coalesce and optional access never swallow operational cases.

A single-outcome activity propagates through its ordinary continuation. A multi-outcome activity requires a route with stable ID `operational`; it neither selects an application result nor activates every alternative. Parallel distributes the case along its explicit branches. An operational-only Return has no `outcome` or `value`; publication rejects connecting a successful path to it. Return still requires all outstanding work to settle.

The inspector provides **Recover from upstream failure**, the type-aware **Recovery input** editor and **Add operational continuation**. Contract discovery exposes `recoveryInput` and `operationalContinuationRequired`. Binding discovery accepts `recovery: true` for the failure-mode editor. These are execution controls, not public union types.

Native slot declarations and operational envelopes are validated on restoration. A single native run store remains authoritative; background tasks return captured completions for foreground publication. Run/session values, original failure evidence, callable receipts and original model call IDs retain their identities. Process loss before a local background job has delivered a durable completion is reported as interrupted or uncertain, never automatically replayed.

The aggregate `Xin:Values` development format is incompatible with native slots and is rejected. Stop the development server and explicitly choose a fresh private state directory, or archive and reset the old directory yourself; the server does not migrate or delete it automatically. No deployed workflow migration is provided. See [functional binding architecture](functional-bindings.md) and [qualification progress](workflow-port-implementation.md) for executed checks and remaining implementation work.


## Dynamic configuration and trusted tool arguments

Providers and models belong to individual AI activities, never the workflow or session creation form. `inferenceSettings` supplies typed bindings for provider, model, reasoningEffort, temperature, maxOutputTokens, contextBytes, skills and tools. Runtime resolution still checks the selected provider/model, capabilities, resource grants and host budgets. Dynamic skill/tool selection may only narrow the configured set.

Every Managed Agent, Custom Agent or Intelligent Dispatch callable/tool must be explicitly assigned. `toolArguments` maps exact selected callable revisions to workflow-owned top-level object arguments. Each property is removed from the model-facing argument schema. A model supplying that property is rejected, not overwritten. Selection occurs before bound values are resolved; values are frozen once per Managed Agent/Custom Agent/Intelligent Dispatch visit and preserved across suspension. Final combined arguments are checked against the pinned input contract before child admission. This mechanism does not grant tool or workspace authority and cannot bypass mandatory approval.

Question prompts use String bindings and are resolved and persisted before suspension. Responses retain their own contract: Confirmation returns Boolean; Choice selects its stable option ID and produces that option's typed literal. Recovered questions are not rebuilt from mutable state.

The native module abstraction remains one structured `TInput` and one structured `TResult`, with native Elsa result output. DTO properties provide named fields. Unsupported native constraints fail registration; public schemas never describe internal operational wrappers. Native protocol adapters retain JSON encoding at the provider/tool boundary only.


Managed Agents with history enabled persist their native Agent Framework session, including model tool-call IDs and logical tool results, through the existing transactional cross-run checkpoint. Checkpoints are keyed by activity within the pinned workflow session. Concurrent Agents stage independent entries atomically; one Agent cannot read another's history. Checkpoints commit with successful workflow/session completion and are discarded on terminal failure or uncertainty. Model/provider binding changes are rejected before a provider request. Custom activities use only their supplied Context and never restore this session. Managed Inference has no conversation-history mode. There is no separate conversation database.

See [native memory integration](native-memory-implementation.md) for commit boundaries, payload logging, fail-closed persistence and qualification.

## First-class Context and the AI catalogue

The public catalogue distinguishes Managed Inference (String, one request), Custom Inference (Context, one request), Managed Agent (String, MAF-managed loop), Custom Agent (Context, durable Xin-owned loop), and Intelligent Dispatch (String, one model-selected callable). Old Agent/Inference kinds are removed; recreate or republish development definitions explicitly.

`{"type":"context"}` is a portable, bounded structured message value; it is never an implicit String conversion. See [Context implementation](context-ai-implementation.md) for the message contract, supported content and provider restrictions. Custom results expose `context` and `response` (`messages`, `text`, nullable `finishReason`). Custom Inference returns requested calls without executing them.

Create Context explicitly creates a user message from String. Construct Object with a Context contract can construct structured messages using ordinary bindings. Append Context combines ordered message lists. Select Context retains explicitly supplied zero-based message indices in original order. Each transformation validates the resulting call/result sequence and returns a new value. None synchronises execution or automatically compresses Context.

`contextWorkflow` selects a pinned callable `binding`, a successful Context-producing `outcome`, and its publication-pinned `revision`. The selected child runs before each custom model request. Its output replaces working Context. Other application outcomes, operational failures, cancellation, faults and uncertainty do not dispatch the following model request. Custom activities reject managed history, injected instructions, skills and text streaming. Instructions must be explicit Context messages.

Development database schema 7 separates interaction identity from owning occurrence for repeated tool approvals. Preserve the old state directory and choose a new empty state directory; there is no migration or automatic deletion. Each approval applies to one proposed operation and cannot authorise a later call in the same Agent occurrence.
