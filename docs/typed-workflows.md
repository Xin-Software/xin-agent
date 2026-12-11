# Typed workflows and shared contracts

A workflow opts into typed data by declaring `data.version = 2`. Its result contract, variable declarations, activity inputs and terminal returns travel with the graph. The wire representation uses JSON values and a bounded subset of JSON Schema. JSON strings retain their spelling and type, including strings such as `"1"` and `"false"`.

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
| reference | `{"kind":"reference","source":"build.success"}` yields the declared property value |
| template | `{"kind":"template","value":"Attempt {{vars.count}}"}` yields text |
| object | A properties map supplies one binding per constructed field |
| convert | A from binding and a to operation select the conversion |
| has | Test whether the source object contains the named property. A present null returns true. |
| safe | Read the named property. A null parent, absent property or null field produces an explicit JSON null. |
| require | Read the named property. A null parent, absent property or null field fails the activity. |
| coalesce | Read the named property, resolving the fallback binding only for a null parent, absent property or null field. |

References can select the complete output by activity ID, required nested properties, `input` for a callable, `vars.NAME`, or `vars.session.NAME`. Reading an optional property directly requires a guarantee of presence. Authors can pass its enclosing object intact. Object construction can omit optional fields. Field omission and an explicit JSON null retain different meanings.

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

Run and session variables and visit results use the existing SQLite records. The storage representation is serialized JSON for version 2. A direct reference decodes the stored value, traverses properties and passes the resulting JSON element. A template alone formats it as text. Variable mutation and the visit receipt share a transaction. A restart reopens the pinned workflow and its resolved declarations. Model or tool side effects, approval intents, child receipts and human bookmarks continue to use their existing accounting paths.

A tool input is checked before dispatch. Returned JSON is checked before it becomes workflow data. Callable inputs are checked at child admission and outputs at delivery. Agent and Inference can select an inline or named response schema. A provider advertising structured output receives a native JSON-schema response format. The completed response is validated even when the provider only supports text generation. Public results expose JSON values, including false and null. A failed execution has its own state independent of an application's result fields.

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

Typed admissions use input.value where the entry declares a shared contract. Older prompt-based entry points remain available. Clients saving an existing typed draft must advertise dataVersion 2. Unknown workflow fields are rejected by the server's strict deserializer. Refer to the machine-readable [REST contract](openapi.json) and [RPC contract](rpc.schema.json).

## Migration and examples

A graph without a data declaration retains its historical string, interpolation and numeric parsing behaviour. Existing drafts, tool snapshots and published revisions can continue in that representation. Migrating is an explicit new draft or revision. Keep existing sessions on their pinned revision and start a new session for the typed definition. A release can retire legacy authoring after active sessions, supported clients and retained definitions have been audited. There is currently no scheduled removal of legacy execution support.

The offline migration helper accepts an exported text-only design and a fresh workflow ID. It writes a candidate to stdout, preserving digit strings as strings. It stops for manual authoring decisions on arithmetic, interpolation, callable contracts, session state and other ambiguous cases. Review the candidate in the editor and run the normal server check before publication.

```sh
python3 scripts/migrate-workflow-data.py original-design.json my-typed-copy > candidate.json
```

The [examples directory](../examples/typed-workflows) contains ordinary workflow design documents. Use New workflow → Import draft, or supply one as the design field to workflow/manage/save with its ID, current draft revision and publication basis. Open the saved draft in the web editor to modify, check, try and publish it. For an entirely graphical starting point, choose the Typed counter or blank typed template.

| Example | What to exercise |
|---|---|
| counter.json | Increment an integer from zero to three. A string operand fails publication. |
| review-workflow.json | Register review-result.json and review-tool first. Inspect the Boolean and array property bindings. |
| local-review.json | Return a local structured variable from a callable workflow. |
| compose-reviews.json | Register review-tool and summary-tool. Bind one complete result into the next tool. |
| convert-count.json | Enter decimal integer text and increment it. Invalid text fails conversion. |
| optional-approval.json and approval-agent.json | Publish the callable first, grant the tool and callable resources, then select the exact callable revision in the parent Agent's tools. The session flag governs the workflow's optional question. Platform restrictions are enforced independently. |

## Refinement engineering report

Reviewing commit 518a245 confirmed that the typed validator rejected dynamic inference settings, bound questions and failure edges. The right operand of a condition inherited the left operand’s assignment bounds. The governed dispatcher selected its final output check from the caller representation, although JSON-stdio packages already checked their declared output in their process adapter.

### Runtime configuration and authority

Agent and Inference accept an optional `inferenceSettings` map keyed by `provider`, `model`, `reasoningEffort`, `temperature`, `maxOutputTokens`, `contextBytes`, `skills` or `tools`. Each entry is an ordinary value binding. A bound setting takes precedence over the corresponding static field. The server checks reachable sources and destination contracts at publication. A provider binding chooses a registered connection by identifier. The provider adapter checks the selected model, available capabilities, grants, credentials, options and request budgets before dispatch. A model binding without a named provider selects an eligible registered model profile. Skill and tool selections can narrow the activity’s configured lists. Workspace selection remains associated with the session and its resource revision. The Elsa visit persists the effective row for a resumed model turn.

A typed human activity accepts its question through `value`. Literal, reference, template and string-producing conversion modes all resolve before the question and bookmark are staged. The existing text field also accepts a template. Entry human activities retain their admission semantics. Confirmation produces a Boolean and routes through approve or reject. An already pending question retains its rendered text.

An Agent or Inference row can declare `toolArguments`, keyed by the exact callable selection from `tools` (including its revision). Each entry maps top-level object properties to ordinary typed bindings. Publication checks every configured entry for availability and type compatibility. A dynamic subset selects which declarations the model sees. The server removes each workflow-owned property from that declaration and its required list. A model call supplying any owned property fails before child admission. The complete object is validated against the original contract. The existing single-tool `boundArguments` spelling remains valid. A row using both spellings is rejected.

Bindings resolve at each proposed invocation, before admission. The resulting child input, pinned binding and call ID persist with the invocation. Consuming its receipt never evaluates its arguments again. Subsequent Agent rounds can make new proposals under the effective selection for that visit. The child receives only its explicit arguments and existing resource scope. Native approvals and resource permissions apply independently.

### Inference with callable tools

Typed Inference performs one provider request. A reply without a function call supplies ordinary text, or one JSON value validated against `responseSchema` when configured. A single callable result supplies the activity output directly. Each configured callable's pinned output schema must be structurally assignable to the Inference output, including nullability. Publication checks the full selectable set. The host decodes a completed receipt using its callable contract, then validates the logical value at the activity boundary. Historical plain text and schema-encoded strings both produce a single string, including text resembling JSON. An application result reporting rejection is a successful value.

If a provider proposes multiple callable invocations in one typed Inference response, the activity fails before admitting any child. Use an Agent when the model should consume one or more receipts and continue. Operational child failure or invalid output can follow the usual failed edge. Cancellation and ambiguous delivery retain their existing safeguards. Historical text-workflow Inference retains its existing single receipt and serialized receipt-list formats. A pre-release typed Inference already suspended with a multi-call batch cannot deliver that batch as a successful scalar on upgrade. Its admitted children are never dispatched again by receipt decoding.

### Final refinement against e328db7

The review confirmed that Inference previously copied receipt wire text into its output and lacked a callable-to-output publication check. Workflow-owned arguments were also shared across an entire row. The changes above reuse the existing callable codec, structural validator, Elsa bookmark and invocation ledger. No database migration is needed.

The closed failure object contains required `code` and `message` strings and optional `evidence` with `runId` and `visitId`. Recognised conversion, tool-output, resource-denial and child failures receive fixed descriptions. Existing codes retain their meaning. Diagnostic text contains no arguments, credentials or provider exception text. Use the authorised run trace for visit evidence. A failure description carries no retry guarantee. Provider outcome uncertainty continues through the existing accounting and recovery path. Evidence identifiers do not confer access to execution data.

Publish `optional-approval.json` and `collection-review.json` first. The `governed-reviews.json` example includes both exact revisions from qualification. If local tool revisions yield different child hashes, select the two locally published revisions and configure their argument ownership in the inspector. In the visual editor the equivalent setup is to select both callables and open each argument ownership panel. Both children receive the trusted approval mode. Only the collection reviewer receives the workflow-selected collection. The model supplies the proposed description and sees only the wrappers.

The final qualification exercises use the simulated provider, real provider protocol adapter, external tools, SQLite and native Elsa workers. They check ordinary and structured responses, receipt decoding, multi-call refusal before dispatch, publication errors, projected model schemas, a dynamic subset, protected-field spoofing, child restart and a single completed underlying tool operation. A separate recovery test revokes a callable while a typed Inference is waiting and injects an interrupted receipt at the offline durable delivery boundary. Both paths prevent successful output and ordinary failure recovery. Chromium exercises both argument ownership panels, a session binding, saved configuration and the server’s incompatible-output finding. The independent module fixture covers nested records, integral bounds, nullable collections, required properties, unsupported schema features and a rejected validation attribute. The native extension still exposes one structured input and one structured result.

Five interleaved clean starts per binary and 15 warm typed tool runs per binary on the same host produced these medians:

| Measurement | Reviewed e328db7 | Final refinement |
|---|---:|---:|
| Startup | 1,005 ms | 1,002 ms |
| RSS at readiness | 125,600 KiB | 126,824 KiB |
| Validation | 1.73 ms | 1.63 ms |
| Binding discovery | 1.67 ms | 1.64 ms |
| Publication | 15.40 ms | 14.46 ms |
| Complete tool workflow | 51.42 ms | 52.62 ms |
| Persisted block value | 79 bytes | 79 bytes |

The end-to-end ranges overlapped (47.45–78.57 ms and 48.72–86.96 ms). These single-host observations include concurrent qualification work and do not establish a statistically significant regression. The workload measures deterministic tool execution. Live model latency and high-concurrency callable batches were outside the measurement.


### Failure, comparison and optional data

Connect a `failed` outcome to a recovery activity or a terminal return. On this edge, `failure.ACTIVITY` contains `code`, a safe `message` and optional scoped `evidence`. Codes include `contract_invalid`, `activity_failed` and `child_failed`. The contract makes no retryability promise. On a success edge the activity ID exposes its ordinary typed output. At a merge, the validator intersects the values guaranteed on each alternative incoming edge. Re-entering an activity in a loop replaces its prior outcome guarantee. Unresolved external intents and interrupted descendants use the existing uncertainty machinery. A valid application rejection or process exit code remains an ordinary result.

Scalar equality compares JSON values. Integers and fractional numbers share the portable numeric domain for comparisons. Ordering requires non-null numeric operands. Bounds and enum membership still constrain assignment. `isNull` and `isNotNull` inspect a nullable reference without a right operand. Conditions support neither object ordering nor structural object equality.

For example, `{"kind":"coalesce","source":"review","property":"summary","fallback":{"kind":"literal","value":"No summary available"}}` reads one declared property of an available parent. All four property operations require the parent binding to be initialised. Ordinary references still require a guaranteed property. The positive branch of a presence check can consume a field with `require`. The server checks the assertion at runtime. Comparing unrelated contracts and indexing arrays remain outside this subset.

### Invocation and extension boundaries

Newly packaged tools carry contract version 2 in their immutable snapshot. The shared governed dispatcher validates the input and returned JSON even for historical callers and administrative tool tests. A snapshot with no version retains the prior execution path and revision digest. Typed callers may request stronger validation from an older tool. The ledger records successful completion only after result validation. A failed result check leaves any existing side-effect intent unresolved.

Callable model functions and deterministic tool calls take an argument object. A non-object logical input uses one `input` member. A non-null object contract uses the object itself. The callable adapter extracts the logical value at child admission. Legacy string contracts use plain text at the child boundary. Shared schema contracts use one JSON encoding, even for strings, arrays and null. The Agent receives the decoded logical result using the original provider call ID.

The generic native activity continues to expose one structured input and one Elsa result. DTOs and collections provide named fields through the ordinary schema-driven inspector. Registration projects integral bounds, enum members, nullability, required properties and supported integer range attributes. Unsupported annotations or schema constructs produce a registration diagnostic. Multiple independent runtime ports and general Elsa expression authoring would need a public identity for each port and durable storage and availability rules for each output. Those remain outside the implementation.

### Protocol and editable workflows

`workflow/manage/contracts` returns inference setting schemas, comparison operators, the right operand contract, the success schema and a failure schema. Binding discovery accepts `after: true` and an optional `outcome` when selecting a terminal return. The browser uses these operations for dynamic configuration, comparison controls, prompt references and failure-specific output selection.

| Editable example | Qualification scenario |
|---|---|
| dynamic-model.json | Classify input, choose one of two model IDs, and invoke an Agent. Configure the local provider and replace the example model IDs with models available on that connection. |
| optional-approval.json and approval-agent.json | Publish the child, then select its exact binding on the parent. A session setting controls the child question. |
| recover-review.json | Route a tool failure to a typed terminal message. The qualification fixture selects a tool returning a deliberately invalid ReviewResult. |
| retry-count-input.json | Follow a conversion failure back to a text question and submit a corrected number. |
| optional-tool-summary.json | Register optional-summary-tool, invoke it, and supply a fallback when its summary is absent. |
| bounded-comparison.json | Compare an integer bounded to 0–10 against 20.5. |
| review-workflow.json, agent-review.json and legacy-review.json | Invoke the globally typed review tool directly, expose it to an Agent, or invoke it from a historical workflow. For the fixture Agent and historical caller, supply a JSON object with a string description in the opening message. Resources → Tools provides the administrative test entry point. |

### Refinement qualification and measurements

The full local qualification script passed 60 .NET tests and its service, provider, workflow, module, administration, package and installation journeys. The native systemd user-unit check skipped on this host because a user service manager was unavailable. Go race tests, the graph-adapter test and the independent Chromium journeys passed. Chromium published a dynamic model configuration and a confirmation template. It also published and ran a tool workflow with a property assertion and an outcome-specific failure binding.

The integration tests exercised both model-selection branches, denied and missing providers, unsupported reasoning and an output reservation above the host ceiling. A parent Agent resumed after a server restart with its child confirmation pending. The child retained the same question, and the parent received its structured result. A model attempt to supply the workflow-owned approval flag failed. Explicitly disabling optional approval in trusted state allowed execution. A process interrupted after consuming mandatory approval remained uncertain even with a connected failure route.

The same intentionally invalid external tool revision produced failure evidence from administrative testing, deterministic calls and Agent calls under both workflow representations. Other cases covered scalar, nullable, array and object callable round trips, JSON-looking strings, nested global revision pins, a parallel arm recovering from a conversion error, and a native DTO activity routing an exception. Starting the upgrade qualification on 518a245 and resuming on the refined build passed. Both binaries returned the same installed descriptor for a package originally registered by 518a245.

Measurements used Release builds on the same Linux x64 machine. Five interleaved clean starts per binary measured protocol readiness and RSS. The remaining rows use medians from fifteen warm typed review-tool runs per binary, with an initial warm-up excluded. The tool interval includes the Python process. Stored bytes cover the SQLite block-value payload. They exclude database pages, the journal and Elsa checkpoints.

| Measurement | Reviewed 518a245 | Refined candidate |
|---|---:|---:|
| Startup | 0.963 s | 0.965 s |
| RSS at readiness | 125,864 KiB | 126,024 KiB |
| Validate workflow | 1.55 ms | 1.42 ms |
| Discover compatible bindings | 1.70 ms | 1.77 ms |
| Publish workflow | 13.81 ms | 13.96 ms |
| Activity start to tool start | 0.78 ms | 0.83 ms |
| Tool start to completion | 27.82 ms | 28.20 ms |
| Complete tool workflow | 49.20 ms | 50.70 ms |
| Stored block values | 79 bytes | 79 bytes |

Complete-workflow samples ranged from 45.09–69.28 ms on the reviewed build and 47.46–69.22 ms on the refinement. This single-host sample cannot establish a statistically significant performance change. Reproduce the warm measurements by running scripts/measure-types.py on each binary with --repetitions 15. Supply --baseline for the interleaved startup comparison.

Provider qualification used local fixtures. Production provider latency and model quality remain unmeasured. Selected workspaces still use session configuration. Workflow-bound arguments currently target top-level properties of non-null callable object contracts. Native and external tool argument projection is deferred. Optional-data handling uses explicit access, fallback or assertion. General branch-based type narrowing and multiple independent native runtime ports remain outside the supported authoring model.

## Initial candidate qualification and measurements

The automated cases cover schema compilation and assignment, native module projection, incompatible publication, Python packages, Agent calls, child confirmation, revision changes, typed session continuation and durable restarts. The browser exercises editing, publishing and running a numeric counter and constructing a tool input and consuming a typed result property. The scripts are in tests, clients/web/tests and scripts/qualify.sh.

The full qualification script passed its 55 .NET tests, service and provider integrations, module registration, administration, package generation and installation checks. The native systemd user-unit test skipped because the environment had no user manager. The workflow authoring and recovery suite also passed when started on revision 8b726f2 and resumed on the new build. The separate Go, graph-adapter and Chromium tests passed, including the global type creation and dependency inspection journey.

Five clean starts per binary, alternating builds, gave median protocol readiness of 0.942 seconds at revision 8b726f2 and 0.963 seconds with typed workflows. Median RSS at readiness was 125,372 and 126,708 KiB respectively. Pass --baseline to scripts/measure-types.py to reproduce the comparison.

The workflow measurements used ten warm runs per representation in the current release build. With the review type and tool registered, readiness took 1.017 seconds and RSS at readiness was 128,484 KiB. This is a single-host measurement under local load. The block-to-tool journal interval includes activity input resolution and dispatch preparation.

| Median measurement | Historical workflow | Typed workflow |
|---|---:|---:|
| Publication | 13.41 ms | 14.07 ms |
| Block start to tool start | 0.72 ms | 0.73 ms |
| Tool start to completion | 27.96 ms | 28.10 ms |
| Complete tool workflow | 50.18 ms | 50.25 ms |
| Stored block value payload | 79 bytes | 79 bytes |

The two execution modes run in the same binary. These measurements do not isolate schema compilation from other work or measure the total size of a SQLite database. These figures describe candidate 518a245.


### Outcome-specific ports: first implementation increment

Typed Choice options declare `output: {schema: ..., value: ...}` on each non-failure route. Values are literals with native JSON types. Schemas may reference local or global types and are resolved with the published revision. No common Choice result schema is inferred. Bind an option through `ports.ACTIVITY.OPTION`, optionally followed by required object-property paths. Publication rejects consumers on other branches and incompatible contracts. Other activities also expose outcome-addressed aliases through the same binding discovery API.

Human responses select stable option IDs. `options` lists those IDs and `optionDescriptors` supplies editable display labels. Labels never determine a value or its type. The editor provides per-option schema and literal controls. Changing a schema retains the configured value for validation rather than silently converting it.

This increment still uses the existing run-value store and execution projection. Port addresses are views of the existing authoritative output, not separate copied values. Native occurrence-scoped memory, universal template adoption, token scheduling and cancellation subscriptions remain subsequent implementation work described in workflow-port-design.md. The later increments below add explicit boundaries and named callable outcomes. Historical workflow removal is not yet complete. Do not interpret this increment as qualification of those mechanisms.


### Explicit Workflow Input and Return

The `Workflow Input and Return` template creates one Workflow Input and one Return, connected through the independently declared schema-based callable contract. Input emits the admitted value at `ports.ACTIVITY.done`; object properties are accessible through the existing typed property bindings. The Input cannot be duplicated or removed through the editor and publication rejects any second entry or route back into Input.

Return consumes a typed `value` binding and completes its selected declared terminal outcome. It does not edit the public contract. Multiple mutually exclusive Returns may implement that same contract. Explicit-boundary workflows must route all terminal paths through Return. Publication rejects Return within an unsynchronised parallel branch; runtime checks native queued/running work and bookmarks plus existing child and uncertainty evidence. A cancellation request is not sufficient for successful completion. Return neither waits for outstanding work nor cancels it.

The initial boundary projection used the single-output callable protocol. The named outcome extension below is now the default for the Input/Return template. Universal conversion of all templates remains outstanding. The old boundary-less templates have not yet been removed. See [implementation progress](workflow-port-implementation.md) for qualification scope and remaining work.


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

Call Workflow projects each selected child's outcome as an independently typed port. Inference uses `toolAssignmentIds`, a map from each configured pinned callable binding to a stable assignment ID. Its `response` port carries the declared model response type (String by default); each assigned child's terminal outcome has a separate port. The one-request, at-most-one-call rule remains. Child values do not have to satisfy the direct response schema, and no extra model turn reconciles them. Dynamic tool selection may narrow the configured set, but cannot introduce another callable or change its declared ports.

Use `workflow/manage/contracts` → `declaredOutcomes` to obtain port IDs, labels and schemas. IDs are deterministic SHA-256 encodings of the assignment/outcome ID tuple (the activity ID serves as the assignment for deterministic calls). Consumers should obtain them through discovery rather than derive them from labels. Retain the assignment ID when deliberately updating its pinned callable revision. Removed outcomes and incompatible changed contracts invalidate affected connections. The editor flags obsolete routes and adds missing ports on explicit author action; it does not silently delete consumers. The current map permits one assignment per callable binding on an activity.

Typed bindings use `ports.ACTIVITY.PORT`, with ordinary execution routes selecting the same port ID. The selected value is available only on that outcome's execution path; a whole-activity binding is rejected for independent outcomes. The existing counter-based scheduling and single authoritative block-value store remain in use in this increment.

Run responses and child invocation receipts expose `outcome` independently of `result`/`output`. The existing atomic reply receipt stores the terminal outcome, rejects competing Return visits or outcome changes, and supports duplicate delivery of the same selection. Child result validation uses that exact outcome and its pinned schema. Null remains JSON null, and JSON-looking strings remain strings.

Agent continues its iterative model loop and receives a logical `{ "outcome": "clarify", "value": "[1,2]" }` result, associated with the original model call ID. Deterministic calls and Inference expose the value directly on the selected port; authors do not unpack an envelope. An application outcome called rejected/absent is a completed invocation. Execution faults, cancellation and uncertainty retain their separate handling.

The named form is available through Call Workflow and assigned Agent/Inference callables. Generic Invoke Tool still has a single-output descriptor and therefore does not advertise named-outcome workflows; use Call Workflow for these. The transitional single-output form still executes while the remaining historical paths and templates are removed. There is no migration subsystem. Single-output Inference without assignment IDs retains its old validation; opting into port projection separates its response from callable results.

The Contract inspector edits outcomes independently; Return selects one and shows the corresponding typed binding editor. The Input/Return template starts with a String input and named String `done` outcome. [named-outcomes.json](../examples/typed-workflows/named-outcomes.json) demonstrates Object, String and Null outcomes selected through an ordinary Choice.

### Explicit scheduling: Parallel, Merge and Join

New Input/Return and Parallel questions templates declare `scheduling: "explicit"`. This selects Elsa's native token-based flowchart execution for that published revision. `Parallel` activates its declared branches. `Merge` converges mutually exclusive alternatives; `Join` waits for all expected parallel contributions. Neither Merge nor Join resolves data dependencies or accepts a data input; their completion value is Null. Ordinary activities read their configured typed bindings only when execution reaches them.

Publication currently supports acyclic, structured fork/join regions. Parallel branches must all reach their corresponding Join, with one incoming contribution per branch. Converge conditional alternatives through Merge before entering Join. Multiple incoming activity predecessors require an explicit Merge or Join. Parallel paths entering Merge, alternatives entering strict Join, unavailable branch-specific data, premature Return, concurrent variable access and unstructured cycles are rejected. Some overlapping or partially synchronised fork shapes are conservatively rejected; nest Parallel/Join regions to make the expected contributors explicit.

Loops are deliberately unavailable in this mode until native occurrence-scoped values and authority are implemented. The existing activity-keyed run storage must not silently supply a previous iteration's value or retain an unrelated iteration's restrictions. This restriction does not introduce a custom loop scheduler or correlation mechanism.

The compiler pins native `Cascade` metadata for ordinary/alternative convergence and `Merge` metadata for strict Join. Import verifies the metadata against the public scheduling contract. A small execution-pipeline adapter selects the native mode on each workflow's own execution context; it does not change process-wide Elsa flags. The mode is persisted by Elsa and restored from the immutable revision. Definitions without this field retain counter-based execution during the remaining historical-path cleanup.

A connected `failed` route remains an ordinary recovery path and may rejoin its parallel region. An unhandled failure faults native execution; it does not emit a synthetic unconnected completion and leave Join waiting for an impossible arrival. Existing fault/uncertainty classification, child cancellation, interaction invalidation and durable side-effect evidence remain authoritative. No retry is inferred from a failure or cancellation.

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

## Native run-value checkpoint

Explicit scheduling graphs store run variables and produced activity values through Elsa's persisted workflow properties. Presence is represented by an actual key, independently of zero, false, null or empty text. Outcome IDs are stored separately from the logical value; port aliases are derived read views, not additional authoritative mutable values. Bindings reject an outcome that was not produced.

Xin retains immutable invocation input, transactional session staging, execution evidence, resource scopes and invocation receipts. Explicit graphs no longer write run variables, activity values or routed input copies into `block_values`. Session initialisation and successful-run commit retain their existing transaction semantics. A transient serialization adapter still supplies the existing binding/configuration APIs; it does not change JSON value types or persist another mutable copy.

Trusted callable arguments are resolved once before an Agent/Inference occurrence's first model request and persisted in its native configured-row checkpoint. Dynamic selection is applied first; excluded callables receive no binding configuration. Child admission retains the resulting arguments in its existing durable receipt. Model attempts to supply workflow-owned fields remain errors.

This storage change applies to the current explicit acyclic mode. It does **not** qualify lexical loop scopes, per-iteration authority or cancellation-source occurrence lifetimes. Those remain required before enabling explicit Loop/Race. Earlier non-explicit paths still use their existing store pending their removal; this is not a completed typed-only migration or compatibility commitment.

## Best-effort cancellation and settlement

Explicitly scheduled workflows can configure `cancellationSources` on eligible activities. Each entry is the stable activity ID of a `Cancel` or `Race` source in the same pinned invocation. This is a configuration relationship, not a JSON data value or an authority grant. Sources may be referenced before they run. Duplicate, unknown, self and boundary subscriptions are rejected.

`Cancel` latches its signal in Elsa's persisted workflow state and requests cancellation only of subscribers. Pending/suspended native activity contexts and bookmarks are cancelled through Elsa. Associated human questions are closed; admitted child invocations receive cancellation through the existing parent-child dispatcher. A later subscriber observes the latch before dispatch. Signals in a Loop body belong to that child invocation and cannot cancel another iteration.

Cancellation is **best effort**. In particular, Elsa's foreground scheduler awaits an activity's work: a sibling signal does not promise to pre-empt an already running provider or tool request. A completed operation stays completed. No retry, rollback, stopped-process guarantee or resolution of an uncertain side effect follows from a cancellation request.

`Race` accepts completions from at least two distinct producers, with one connected outcome per producer. It persists the first processed winner and signals its subscriptions. Each producer projects an independent result port, with stable identity derived from Race and producer IDs. Arrival order is native execution order, not wall-clock timestamps. Later arrivals do not replace the winner. Race uses native Cascade activation, not Elsa's ancestor-cancelling Race merge mode.

Use `Wait for settlement` before Return after Race. This activity bookmarks until native work and child operations have settled. It does not infer success from a cancellation request; uncertainty and interrupted children prevent successful Return. Cancelled branches cannot provide a strict Join token, so publication rejects a strict Join downstream of a cancellable branch. Use settlement for cancellation-aware convergence. Settlement is invocation-wide, so unrelated ongoing work is awaited rather than cancelled.

## Native callable Loop

`Loop` selects one pinned callable body, an initial typed `value`, and `repeatOutcome`. The repeat outcome must be assignable to the body's input contract. It supplies the next iteration's input; all other terminal outcomes become independently typed Loop output ports. There must be at least one terminal outcome besides repeat.

Elsa's native `While` and its structured body own repetition. Every iteration admits a fresh ordinary child invocation. Body outputs and workflow variables are therefore iteration-local; values cross iterations only through the explicit repeat payload. Session state retains its documented session lifetime. The same callable revision is used after restart and for all later iterations, even if a new body revision is published. The enclosing invocation's authority remains in force; body-local restrictions do not accumulate into unrelated next iterations. This design uses a callable body rather than an inline cyclic canvas region.

## Relationship canvas

The editor's Canvas relationships selector defaults to Execution and also offers Typed data and Cancellation. Data edges project direct `value` references and constructed object property bindings. Cancellation edges project the same `cancellationSources` edited in the inspector. There is no independently persisted Drawflow relationship graph. Data connections consult the server's availability and compatibility discovery before assignment; publication remains authoritative. Templates, conversions and deeper expression bindings remain editable in the typed inspector.
