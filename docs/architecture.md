# Xin Agent architecture

## Implemented architecture

The base and AI executables each compose one local service. Both use the same HTTP and RPC host, Elsa runtime and application ledger. The AI executable adds the AI module. Starting either binary and upgrading a populated state directory use the existing deployment procedure.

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

The legacy native Agent uses a session binding and staged checkpoint. Authored Agents reconstruct the requested history from completed turns. An Agent awaiting workflow tools also persists its in-progress framework session with its Elsa bookmark. For upgrade tests, set `XIN_UPGRADE_FROM_BINARY` and `XIN_UPGRADE_FROM_CORE_BINARY` to the previous AI and base executables. Keep the same deployment profile across restarts.
