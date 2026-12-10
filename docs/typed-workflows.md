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

A variable has a stable name, scope, schema, optional initialValue, displayName and description. A missing initialValue means uninitialised. An explicit null is an initial value and requires a nullable schema. Run defaults apply per run. Session defaults apply when the variable has no persisted value. A session keeps its workflow revision. A child can receive selected session data through its callable input. The examples pass the optional approval flag as a Boolean.

| Binding kind | Example and result |
|---|---|
| literal | `{"kind":"literal","value":1}` yields an integer |
| reference | `{"kind":"reference","source":"build.success"}` yields the declared property value |
| template | `{"kind":"template","value":"Attempt {{vars.count}}"}` yields text |
| object | A properties map supplies one binding per constructed field |
| convert | A from binding and a to operation select the conversion |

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

## Qualification and measurements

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

The two execution modes run in the same binary. These measurements do not isolate schema compilation from other work or measure the total size of a SQLite database. Current limitations include conservative rejection of optional property reads, limited arithmetic and comparison operators, single input/result projection for generic modules, and manual schema selection when migrating an ambiguous historical workflow.
