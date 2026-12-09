# Xin Agent architecture

## Implemented architecture

The base and AI executables each compose one local service. Both use the same HTTP and RPC host, Elsa runtime and application ledger. The AI executable adds the AI module. The Dapper branch starts from fresh state. Subsequent restarts reuse the Elsa Dapper database and its paired Xin ledger.

| Project | Responsibility |
| --- | --- |
| Xin.Agent.Core | Plain .NET execution contracts, resource metadata, grants, principal, catalog and persisted authoring types. |
| Xin.Agent.Elsa | Native activities, descriptor discovery, definition import, bookmark handling and execution coordination. Its persistence dependencies are Core interfaces. |
| Xin.Agent.Persistence.Sqlite | Application state, migrations, journal and accounting. Commands share one write transaction when multiple records must agree. |
| Xin.Agent.Tools | Independently registered workspace tools, Bubblewrap isolation and network controls. |
| Xin.Agent.Hosting | Shared bootstrap, transports, authentication, telemetry and wiring for the two databases. Owns the optional external delegation HTTP adapter. |
| Xin.Agent.AI.Module | Agent and inference activities, provider registration, model resolution and Agent Framework tool adapters. |
| Xin.Agent.Service and Xin.Agent.AI | The original deployment entry points. The base executable has no AI SDK dependency. |

The host attaches a subject and roles to each credential. A route may narrow the resources available downstream. The application ledger persists that scope and enforces it when an activity uses a resource. The service owns credentials, published files, SQLite state and workflow drafts.

## Writing a module

The executable supplies compiled `IXinModule` instances. Each registers resources and dependencies in `Configure` and native activities in `RegisterActivities`. Install local tools before the AI module that adapts them. Provider integrations supply their own factories. All inference goes through the resource-accounting client. External dispatch uses a configured HTTP contract with no Xin Runtime implementation dependency.

Use `AddAuthorableActivity<T>` for a module activity. The editor discovers its version, typed inputs, defaults and outcomes from the native Elsa descriptor and the server adds any grant requirement. Bounded strings, booleans and ranged integers are supported. The independent manifest validator exercises both outcomes, typed configuration, grant denial and restart through the production editor and RPC. [Qualification module](../tests/qualification/ModuleAuthoring/ManifestModule.cs)

The row design adds presentation, templates and routing metadata. Publication yields native Elsa activities and connections. The `ModuleActivity` input and result still exchange bounded strings, with structured values encoded as JSON. General typed inter-block dataflow is future work.

## Execution and recovery

A session pins a published workflow revision. A run represents one admission. An invocation associates two runs with the calling activity occurrence. Child runs have independent Elsa instances, workspaces, interactions, evidence and grants. The ledger intersects resource grants at execution time and accounts for usage across the tree. Callable blocks and model tools share the same admission and delivery contract. [Callable workflows](workflow-invocation.md)

One writer coordinates the application transactions for idempotency, admission, child edges, journal entries, resource consumption and session advancement. Elsa persists instance and bookmark state separately. Recovery checks the exact workflow revision and independent evidence. When Elsa retains an already consumed delivery bookmark, the parent becomes uncertain and the child result remains inspectable. [Deployment and recovery](operations.md)

## Compatibility

Persisted activity names such as `Xin.InvokePinned` and `Xin.WorkflowBlock` are explicit Elsa identifiers. The historical row dispatcher, bounded sequence importer and original child lookup remain necessary for pinned definitions and instances. Extension assemblies using the former CLR namespaces must update imports and rebuild. The integration namespace is `Xin.Agent.Workflows`. Custom host composition registers Elsa activities through `IXinModule.RegisterActivities`. A custom invocation adapter must implement `Consume` as one transaction returning the receipts it marked delivered.

The legacy native Agent uses a session binding and staged checkpoint. Authored Agents reconstruct the requested history from completed turns. An Agent awaiting workflow tools also persists its in-progress framework session with its Elsa bookmark. For upgrade tests, set `XIN_UPGRADE_FROM_BINARY` and `XIN_UPGRADE_FROM_CORE_BINARY` to previous AI and base executables using the same database provider. Keep the same deployment profile across restarts.

Each host creates its own Elsa feature module. This avoids the pinned umbrella package’s process-wide service-collection registry. The host selects Elsa's native runtime, management, flowchart and execution pipelines explicitly. Built-in descriptors cover the workflow wrapper, sequence, parallel, condition, flowchart and bookmark event activities. Modules register their own activities and any additional native activity types their definitions use. The host does not scan the entire Elsa core activity assembly. It does not install the Elsa HTTP API, Studio, scripting-language packages, external schedulers or a distributed runtime. The native literal evaluator, runtime maintenance, version store and execution evidence remain in service.

Published bodies and historical pins live in SQLite. A host retains the installed capability metadata, the active workflow-to-version map and a bounded FIFO of validated revisions. An evicted pin is retrieved by exact content hash. Eviction performs no database writes. Active callable discovery and exact historical binding resolution both pass through the resource and publication checks at invocation. Custom implementations of the definition store must support exact-version body and publication lookups and lightweight active-file references.

Extensions built against the earlier inference provider interface must implement `Prepare(ModelConfig)` and rebuild. This validates the configuration and returns a client factory and revision suffix for the configured alias. Resource discovery uses validated metadata. The first authorised use constructs the client once, concurrent calls share it, and host shutdown disposes it. A construction failure remains scoped to that alias until restart. HTTP request failures on an initialised client retain the ordinary per-request handling.


## Elsa persistence on the Dapper branch

Elsa’s management and runtime stores use `Elsa.Persistence.Dapper` 3.11.0 with its SQLite connection provider and FluentMigrator. Xin’s application ledger continues to use its own SQLite transactions. In this provider version Elsa serializes the parent instance ID inside `WorkflowState` and uses a relational column for its parent filter. A branch-local migration adds an indexed virtual column derived from the serialized ID. Native parent queries work across suspension and restart. Extensions reading a returned Elsa entity should use `instance.WorkflowState.ParentWorkflowInstanceId`. The pinned provider’s top-level `instance.ParentWorkflowInstanceId` projection omits that value. Xin’s public execution tree uses the ledger. Recheck this workaround when changing Elsa versions.

## Installed configuration and inference bindings

The shell entry point delegates administration to the selected self-contained host. Tomlyn parses versioned operator configuration. Compiled modules declare configuration fields, defaults, credential references and validation through `IConfigurableModule`. A module binds its own options from `IConfiguration`. Protected credential values enter only the trusted service configuration and redaction registry.

The AI module registers named adapters through `INamedInferenceProvider`. Providers describe authentication, discovery, model capabilities and client construction. Adapters may validate activity-owned `providerOptions`; built-in connections accept the documented shared inference settings. A connection revision identifies its adapter, endpoint and credential reference. The grant key is `provider/NAME`. The bounded client cache leases one client per connection and model, and evicts idle clients. The Elsa activity records the resolved binding; the application ledger independently pins each connection revision used by a session. Neither admission nor accounting depends on the model discovery cache.
