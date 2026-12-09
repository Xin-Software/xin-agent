# Xin Agent architectural evolution

## Implemented architecture

The base and AI executables each compose one local service. Both use the same HTTP and RPC host, Elsa runtime and application ledger. The AI executable adds the AI module. Starting either binary and upgrading a populated state directory use the existing deployment procedure.

| Project | Responsibility |
| --- | --- |
| Xin.Agent.Core | Plain .NET execution contracts, resource metadata, grants, principal, catalog and persisted authoring types. |
| Xin.Agent.Elsa | Native activities, descriptor discovery, definition import, bookmark handling and execution coordination. Its persistence dependencies are Core interfaces. |
| Xin.Agent.Persistence.Sqlite | Application state, migrations, journal and accounting. Commands share one write transaction when multiple records must agree. |
| Xin.Agent.Tools | Local tools, isolation and external delegation. The composition root registers local tools and delegation independently. |
| Xin.Agent.Hosting | Shared bootstrap, transports, authentication, telemetry and wiring for the two databases. |
| Xin.Agent.AI.Module | Agent and inference activities, provider registration, model resolution and Agent Framework tool adapters. |
| Xin.Agent.Service and Xin.Agent.AI | The original deployment entry points. The base executable has no AI SDK dependency. |

New activities opt into editor discovery with an Elsa type and bounded configuration metadata. The row editor exposes registered outcomes and fields. Elsa schedules the graph and resumes bookmarks. Xin records human requests, values, evidence and resource limits. Historical definitions retain their original IDs, JSON and execution path. The compatibility layer still understands the original row kinds.

The host attaches a subject and roles to each credential. A route may narrow the resources available downstream. The application ledger persists that scope and enforces it when an activity uses a resource. The service owns credentials, published files, SQLite state and workflow drafts.

### Local deployment measurements

One Linux x64 base-host smoke run gave the following measurements. Concurrent qualification jobs were running during the migrated measurement, so timings and CPU should be interpreted as individual observations.

| Measurement | Before | After |
| --- | ---: | ---: |
| Self-contained publish directory, bytes | 132,833,596 | 133,055,852 |
| Initial readiness, seconds | 2.898 | 2.769 |
| RSS at readiness, KiB | 159,608 | 161,188 |
| Application and Elsa SQLite files at readiness, bytes | 2,348,032 | 2,364,512 |
| Idle CPU, percent | 3 | 4 |
| Resume and poll, seconds | 0.128 | 0.171 |

Both deployable hosts cross-publish for Linux ARM64. Raspberry Pi startup, memory and resume measurements still require hardware.

## Observations before migration

| Evidence in this checkout | Consequence |
| --- | --- |
| The AI Web SDK executable references the Service Web SDK executable. Service has no AI package reference. Both call `HostApplication.RunAsync`. The AI entry point registers real Elsa activities but also populates a static catalog before host construction. | The base deployment genuinely works without AI. An extension author currently depends on the executable, bootstrap order and shared state. |
| `HostApplication` reads environment variables, builds credentials and tool policy, configures both SQLite stores, starts the worker and maps HTTP. `Protocol` translates RPC but also chooses owners and checks operator authority. | Testing two differently configured hosts or changing authentication touches unrelated code. REST and RPC need to call the same authorized use cases. |
| `WorkflowLibrary.Prepare` branches on the root type. Flowcharts go through `WorkflowDesign.Read/Check`. Other roots go through `LocalDefinitions.ValidateLegacy`, including AI-specific input checks. `BlockDescriptor.Available`, `WorkflowBlock.ExecuteAsync`, the row type and the Python editor also encode activity kinds. | Elsa registration alone does not get an activity through validation, authoring or execution. A flowchart root alone is insufficient evidence that an arbitrary Elsa graph is round-trippable by the row editor. |
| `WorkflowBlock.Follow` writes values and evidence and signals Elsa outcomes. `MarkBlocked` traverses the graph during execution. `WorkflowConnections` also analyses route reachability and definite assignments at publish time. | Keep useful early diagnostics. Having the domain compute which branch can execute risks disagreeing with Elsa on loops or joins. |
| `RunStore.Admit`, `Observe`, `Reserve`, interaction responses and workflow storage use the same connection, synchronization and `Write` transaction helper. Store methods consult static workflow metadata. `RunSession.Entry` even resolves a definition while projecting a response. | Split by operation and caller. Splitting by table, or letting response records consult host state, leaks dependencies and risks partial admission or completion. |
| `Catalog` combines resources, active versions, AI model choices and a policy fingerprint. `WorkflowLibrary` has static graph/body caches. `LocalDefinitions` caches gates. `ActiveRuns` has a process-wide cancellation map. | A second host can observe another host’s configuration or signal its work. Concurrent collections solve races within a map, not its ownership. |
| AI `Models.Add` constructs fixture, OpenAI and Ollama clients, validates their configuration and handles a particular model’s tool compatibility. `WorkflowModel` builds tools by name. `GuardedClient` accounts for calls. | Provider compatibility and tool adaptation can move independently. Selecting a different provider must still pass through the same reservation and settlement logic. |
| `Delegation` already speaks a bounded HTTP contract with configurable routes, external IDs, checkpoint and idempotency semantics. The worker and host still know about this capability. | Preserve the wire contract. Move dispatch/status adaptation behind a module while Xin continues owning the local run, authority and intent evidence. |

## Dependency direction and extension contract

| Boundary | Owns and may depend on |
| --- | --- |
| **Core** | Principal and grants, resource references and selections, execution states and transition commands, policy decisions, persistence and engine ports. Plain .NET. Transport DTOs, Elsa contexts, SDK clients, SQL connections and HTTP status codes stay at their respective edges. Keep public contracts here initially. Extract an Abstractions assembly only when separate consumers demonstrably need a smaller dependency surface. |
| **Persistence.Sqlite** | Implements Core commands and read views, migrations and journal ordering with one application database writer. References Core. Elsa continues using its own supported SQLite persistence integration. |
| **Elsa** | Definition import, descriptor projection, activity pipeline evidence, dispatch, bookmarks and state inspection. References Core and the pinned Elsa APIs. The coordinator supplies run IDs, grants and version pins through this boundary. |
| **AI** | Inference and Agent activities, profile resolution, typed model configuration, provider factories and tool adapters. References Core, Elsa activity APIs, Microsoft.Extensions.AI and Agent Framework. Provider implementations can initially live in separate files. Split a provider package when it brings a distinct optional dependency. |
| **Tools and external delegation** | Local tool definitions, isolation and network policy adapter belong together. External dispatch targets the documented HTTP contract, separately selectable from local commands. Start as separately registered modules. Extract assemblies where this removes dependencies from a host profile. |
| **Service and composition roots** | Configuration, credential authentication, REST, WebSocket RPC, SSE and hosted-service lifetimes. Each thin executable chooses modules and the SQLite/Elsa adapters. Move shared bootstrap out of the base executable before converting AI into a library. Preserve the published service and AI binary names and launch commands. |

Use explicit .NET registration extensions at startup. For example, an AI module contributes its Elsa activities through `AddActivity<T>`, typed options validation, authorable activity registrations, model resource providers and factories through DI. A tool module contributes tool definitions, invocation adapters and their configuration validators. The composition root selects modules once. At startup reject duplicate type/version or provider keys, absent required services and invalid operator configuration before readiness. Enumerate registrations in constructors, build immutable indexes and inject the specific dependency. Keep temporary scopes for Elsa execution and dispose owned clients at host shutdown.

Separate the *installed capability snapshot* from the *published workflow index*. The former is fixed at startup. The latter supports atomic replacement after a successful publish or directory refresh. Keep immutable version lookups for pinned sessions, runs and drafts under test. Inject a host-owned active-run registry with per-run cancellation leases. Audit redaction registrations as well as named catalogs for host-specific secrets. Instrumentation constants and pure validators can stay static.

## Native execution and the editor

Elsa 3.11’s installed `IActivityRegistryLookupService` exposes versioned activity descriptors, typed inputs, outputs and ports. Input metadata includes defaults, hints and sensitivity. Native flowcharts can route declared outcomes. Agent Framework already supplies the tool loop and session serialization; Microsoft.Extensions.AI supplies `IChatClient`, messages and tool contracts. Preserve the distinction between one inference call and an Agent running its internal cycle. [Elsa custom activities](https://docs.elsaworkflows.io/extensibility/custom-activities)

Expose a **curated projection** of those native descriptors. Registration for execution and approval for user authoring are separate decisions. The projection supplies a stable type/version, editable fields, constrained configuration schema, ports, defaults and supported bindings. Modules add only information Elsa lacks for Xin’s purposes, such as required resource grants, entry UI, bounded expressions and whether the activity may cause an external effect. Do not expose secrets or arbitrary executable expressions via serialized descriptors. Apply the same schema, grant checks, size limits and authorable-type allowlist at draft test, publication and file import. Unknown hints may fall back to a bounded schema editor when lossless, otherwise show read-only with a reason.

The row representation earns its place as an **editing projection** with human labels, layout, bindings and diagnostics. Serialize new designs to native versioned activities and Elsa connections. Keep the server-owned draft, compare-and-swap revision and published content hash. Retain native bodies even for graphs the editor cannot safely round-trip. Do not reinterpret a historical hash or silently convert an existing draft. Offer explicit conversion to a new revision. Keep the legacy dispatcher available for pinned definitions until a retention decision makes retirement safe.

Delegate branching, scheduling, joins, loops, instance persistence, bookmarks and resumption to Elsa. Model output required beyond an execution burst as a persisted binding. Xin keeps workflow admission, request authority, prompt queues, limits, effect intents, evidence and reconciliation. Preserve blocked-input diagnostics as observations of missing data and upstream failures. Validate native flowchart join behaviour with the failure, revision-loop and parallel fixtures before replacing any current semantics.

## Persistence, identity and governance

Expose focused **commands and reads**, initially implemented by adapters over the existing writer. Move SQL only after consumers use the ports. For cross-area commands, a single internal SQLite write context owns connection, transaction and journal append. No caller opens a nested repository transaction or performs network, Elsa or filesystem I/O inside the write. Signal workers after commit; the durable queue remains authoritative after a missed signal.

| Contract | Example consistency boundary |
| --- | --- |
| Run admission and execution state | Owner-scoped idempotency lookup, capacity/session exclusion, pinned version and policy, run insert, fingerprint and queued journal event commit together. |
| Sessions and checkpoints | Staging a checkpoint is separate. Successful terminal observation checks prior state, promotes the staged checkpoint, advances session revision, records terminal evidence and clears staging in one transaction. |
| Execution evidence and journal | Other commands append via their current write context. Independent reads retain monotonic sequence, ownership filters, replay gaps and redaction. |
| Resource consumption | Reserve and persist an attempt before the effect. Settle actual usage and evidence once by attempt ID. Ambiguous effects retain open intent across restart. Apply the same pattern to metered tools and delegation with their specific idempotency rules. |
| Human interactions | Stage the request, correlate its Elsa bookmark, and expose only when resumable. Respond checks principal, revision, expiry and cancellation and records the winning transition atomically. Preserve queue order. |
| Workflow definitions and revisions | Compare-and-swap drafts and record immutable versions in SQLite. File replacement, Elsa import and updating the active index span distinct durability boundaries. Recover by content hash and verified importer state. A partially published version must not become the default. |

A principal has a stable **subject ID**, a set of roles and effective resource grants. Keep the two current credentials mapped to the exact existing owner strings `local-runner` and `local-operator` for on-disk compatibility. Future credentials can identify different subjects with the same role. Rotation can keep a subject stable. Owner predicates use subject ID; operator overrides use an explicit policy on the named operation. Workflow definitions remain service-managed. This introduces no per-workflow owners or user-management UI.

Build on the existing type, ID, schema version and revision tuple. A **definition** is inspectable metadata; a **provider** resolves a pinned definition; a **grant** limits operations and constraints; a **selection** binds a permitted revision to an execution scope; **consumption** is a durable attempt and measured use. Model capability metadata describes support (including unknown/model-dependent) for tools, structured output, reasoning, streaming, context limits, usage and session handling. A registered provider factory supplies `IChatClient` and validates provider settings. Keep OpenAI qualification and compatibility in OpenAI, local endpoint restrictions in Ollama, and simulated results in the fixture. The AI wrapper asks Core to reserve and settle. Provider-reported limits can tighten the configured envelope.

For example, a workflow selects a review model and a read-only skill for one branch. Intersect deployment policy, subject grants, workflow grants and parent scope; resolve and persist the selected revisions before use. The sibling retains its original scope. Recheck effective grants on use and resume, fail closed on revocation or incompatible revision, and never widen permissions at a join. Use an explicit downstream selection from common grants when branches disagree. Credential resources expose opaque references, never values; workspace memory and external endpoints also have scope and operation constraints. Keep public catalog metadata separate from invocable handles.

## Extension qualification

The [qualification module](../spikes/ModuleAuthoring/ManifestModule.cs) registers a native manifest validator through the same module interface as the service. Its bounded integer input limits total artifact size. Its two outcomes route an accepted manifest to completion and a rejected manifest to a downstream activity.

From the repository root run:

```sh
dotnet build spikes/ModuleAuthoring
uv run --script spikes/ModuleAuthoring/verify.py
```

The [driver](../spikes/ModuleAuthoring/verify.py) uses the Textual editor, real JSON-RPC, SQLite and Elsa. It checks discovery with the module present and absent, saves an edited draft, restarts, tests and publishes the workflow, then executes both routes. It also checks missing grants, narrowing on an incoming route, continued access in the original session and an explicit unavailable-version error when the host omits the module. Only the qualification host registers this capability.

The [upgrade test](../tests/workflow_authoring.py) accepts `XIN_UPGRADE_FROM_BINARY`, the absolute path to an earlier AI executable. It creates the initial state with that executable, then restarts into the current build and exercises the published workflow and pinned session. The [service smoke test](../tests/service_smoke.py) independently interrupts the application terminal transaction after Elsa completion and checks operator reconciliation on restart.

## Migration sequence and exit criteria

1. **Record the baseline.** Capture a populated database pair, published files and expected API traces with queued work, a suspended prompt, a pinned session and an unsettled effect. Run the current store, host, authoring and editor suites. Save binary names, schema versions, SQLite settings and local/ARM64 package measurements as comparison points.
2. **Remove ambient host state.** Introduce the composition root, host-owned indexes, cancellation registry and subject mapping. Keep protocol responses, owner IDs, workflow hashes and provider revision algorithms stable. Exit when two hosts in one process have different catalogs, policy revisions, credentials and cancellation signals with no leakage.
3. **Deliver one vertical extension.** Register opt-in authorable native types, expose versioned descriptors and implement generic form controls and constrained native import. Reuse the spike as the first production-path acceptance test. Add a module-owned bounded numeric field and a grant requirement; compose both branches into downstream activities. Through real RPC, edit, save, restart, try, publish, start a session and execute both routes. Prove denial without the grant and absence from discovery in a host omitting the module. Review the diff: adding the qualification module may change its code, test fixture and composition root only. Ship this acceptance path before converting existing block kinds.
4. **Introduce the persistence ports around current transactions.** Start with evidence reads and resource accounting. Move admission and terminal completion as whole commands. Run injected rollback and process-death tests at each move. Separate the SQLite assembly when Core builds without a SQLite or Elsa reference. Keep schema changes additive and exercise an old database copy before deployment.
5. **Move capabilities behind the seams.** Convert Inference and Agent to registered native activities and their providers to independently registered factories. Move local tools and delegation behind granted resource invocation. Keep external protocol fields, remote correlation, bounded polling and explicit uncertain outcomes. Use contract fixtures against a fake remote endpoint so neither repository references the other. Port remaining blocks one at a time against parity tests. Keep fixtures for both legacy and native session configurations.
6. **Trim the composition roots.** Package a base host with no AI SDK and an AI-enabled host. Remove migrated duplicate validation or execution paths only after new versions and still-supported historical versions pass their respective suites. Compare idle RSS, startup, publish size, SQLite growth and bounded concurrency on the baseline Linux target and a Raspberry Pi before accepting regressions.

Each step can ship behind the existing API and reuse the existing deployment. Keep workflows on the service, one application writer and an independent Elsa database. Defer dynamic loading, remote execution infrastructure and additional stores.

## Reliability gates

Existing evidence includes journal-trigger rollback, full-database admission, queued reopen, decision/cancel races, replay gaps, usage overshoot and v1 migrations in [StoreTests](../tests/Xin.Agent.Tests/StoreTests.cs). The [service smoke](../tests/service_smoke.py) kills a running provider and checks an uncertain outcome. The [authoring](../tests/workflow_authoring.py), [editor](../tests/workflow_editor_smoke.py) and [provider session](../tests/openai_session_smoke.py) fixtures exercise the public paths. The table records the acceptance criteria, including hardware qualification.

| Injected boundary or scenario | Required observation after restart or retry |
| --- | --- |
| Before admission commit, after commit before reply, after reply before dispatch | No partial admission; same subject/key/payload resolves to exactly one run and queued event; conflicting payload fails. |
| Before/after Elsa instance creation, bookmark persistence, human response and resume acknowledgement | Correlate run, pinned definition and bookmark. One visible pending item per occurrence and one decision winner. Resume only from matching independent evidence; unresolved work stays explicitly interrupted or uncertain. |
| After provider/tool/remote intent, after effect before receipt, after settlement before terminal observation | No blind replay. Known failures and unknown outcomes stay distinct. Reservations and evidence remain inspectable. Retry remote create only under its declared idempotency contract and key. |
| After Elsa finishes, before/after application terminal commit; simultaneous cancel or timeout | Terminal state and journal agree. Checkpoint and revision advance once or neither advances. Missing session checkpoint or open intent prevents automatic promotion to success. |
| Between file replacement, Elsa import, application version recording and active-index change | Restart selects a consistent published version; drafts survive conflicts; prior pinned sessions and paused instances still resolve byte-identical definitions. Removing a required module yields an explicit unavailable capability. |
| Loops, fan-out, merges and failed required input | Native graph preserves queue order, human restart, branch routing and operation budgets. A two-input activity never executes with a missing required upstream result. A handled failure follows its declared route. |
| Multiple principals, narrowed resources and independent hosts | No cross-subject read, idempotency collision, resume or cancellation. No privilege expansion through catalog discovery, branch merge, stale selection, credentials or provider/tool dispatch. Operator overrides leave evidence. |
| SDK/provider changes, transport parity and constrained deployment | Fixture, OpenAI simulator and local Ollama pass inference and tool-loop tests with accounting. REST/RPC agree on auth and transitions. Base artifact starts without AI assemblies; ARM64 publishes and runs within the measured envelope. |

Use barriers at named boundaries plus real process termination and reopening of both databases. Assert on durable rows, operation counts at a recording external adapter, Elsa state, journal sequence and client-visible outcomes. A successful HTTP response alone cannot establish these properties.
