# Xin Agent architecture

## Implemented architecture

The base and AI executables each compose one local service. Both use the same HTTP and RPC host, Elsa runtime and application ledger. The AI executable adds the AI module. The Dapper branch starts from fresh state. Subsequent restarts reuse the Elsa Dapper database and its paired Xin ledger.

| Project | Responsibility |
| --- | --- |
| Xin.Agent.Core | Plain .NET execution contracts, resource metadata, grants, principal, catalog and persisted authoring types. |
| Xin.Agent.Elsa | Native activities, descriptor discovery, definition import, bookmark handling and execution coordination. Its persistence dependencies are Core interfaces. |
| Xin.Agent.Persistence.Sqlite | Execution records, operational state and accounting. Commands share one write transaction when multiple records must agree. |
| Xin.Agent.Tools | Independently registered workspace tools, Bubblewrap isolation and network controls. |
| Xin.Agent.Hosting | Shared bootstrap, transports, authentication, telemetry and wiring for the two databases. Owns the optional external delegation HTTP adapter. |
| Xin.Agent.AI.Module | Agent and inference activities, provider registration, model resolution and Agent Framework tool adapters. |
| Xin.Agent.Service and Xin.Agent.AI | The original deployment entry points. The base executable has no AI SDK dependency. |

The host attaches a subject and roles to each credential. A route may narrow the resources available downstream. The application ledger persists that scope and enforces it when an activity uses a resource. The service owns credentials, published files, SQLite state and workflow drafts.

## Writing a module

The executable supplies compiled `IXinModule` instances. Each registers resources and dependencies in `Configure` and native activities in `RegisterActivities`. Install local tools before the AI module that adapts them. Provider integrations supply their own factories. All inference goes through the resource-accounting client. External dispatch uses a configured HTTP contract with no Xin Runtime implementation dependency.

Use `AddAuthorableActivity<T>` for a module activity. The editor discovers its version, typed inputs, defaults and outcomes from the native Elsa descriptor and the server adds any grant requirement. Bounded strings, booleans and ranged integers are supported. The independent manifest validator exercises both outcomes, typed configuration, grant denial and restart through the production editor and RPC. [Qualification module](../tests/qualification/ModuleAuthoring/ManifestModule.cs)

The row design adds presentation and explicit execution, data and cancellation relationships. Publication produces a native token-based Elsa flowchart. Module authors implement `ModuleActivity<TInput,TResult>.Evaluate` using ordinary successful CLR values; the generic module no longer routes through a string execution adapter. Common activity infrastructure handles operational Failure and Cancelled before substantive module logic. Public schemas describe only the successful types. Provider and tool protocol adapters use `DynamicModuleActivity` where their selected resource determines the contract. Run values live in individually addressed native Elsa variables. Operational envelopes preserve successful values, Failure and Cancelled; missing slots remain distinct from successful null. Native execution-turn commits persist the variables, and a strict persistence adapter rejects malformed state. See [native memory integration](native-memory-implementation.md).

## Execution and recovery

A session pins a published workflow revision. A run represents one admission. An invocation associates two runs with the calling activity occurrence. Child runs have independent Elsa instances, workspaces, interactions, evidence and grants. The ledger intersects resource grants at execution time and accounts for usage across the tree. Callable blocks and model tools share the same admission and delivery contract. [Callable workflows](workflow-invocation.md)

One writer coordinates the application transactions for idempotency, admission, child edges, journal entries, resource consumption and session advancement. Elsa persists instance and bookmark state separately. Recovery checks the exact workflow revision and independent evidence. When Elsa retains an already consumed delivery bookmark, the parent becomes uncertain and the child result remains inspectable. [Deployment and recovery](operations.md)

## Compatibility

Only the explicit typed workflow representation is accepted for publication. Workflow Input and Return implement independently declared input and terminal outcome contracts. Obsolete pre-release native definitions and string workflow authoring are not migrated; recreate development state and templates. Extension assemblies must rebuild against .NET 11/C# 15 and the typed module API. The integration namespace is `Xin.Agent.Workflows`.

An Agent awaiting workflow tools persists its in-progress framework session with its Elsa bookmark. Exact callable revisions, authority and original tool-call identifiers survive recovery. Workflow history consists of completed turns; provider and model selection belongs to individual activities.

Published bodies and historical pins live in SQLite. A host retains the installed capability metadata, the active workflow-to-version map and a bounded FIFO of validated revisions. An evicted pin is retrieved by exact content hash. Eviction performs no database writes. Active callable discovery and exact historical binding resolution both pass through the resource and publication checks at invocation. Custom implementations of the definition store must support exact-version body and publication lookups and lightweight active-file references.

Extensions built against the earlier inference provider interface must implement `Prepare(ModelConfig)` and rebuild. This validates the configuration and returns a client factory and revision suffix for the configured alias. Resource discovery uses validated metadata. The first authorised use constructs the client once, concurrent calls share it, and host shutdown disposes it. A construction failure remains scoped to that alias until restart. HTTP request failures on an initialised client retain the ordinary per-request handling.


## Elsa persistence on the Dapper branch

Elsa’s management and runtime stores use `Elsa.Persistence.Dapper` 3.11.0 with its SQLite connection provider and FluentMigrator. Xin’s application ledger continues to use its own SQLite transactions. In this provider version Elsa serializes the parent instance ID inside `WorkflowState` and uses a relational column for its parent filter. A branch-local migration adds an indexed virtual column derived from the serialized ID. Native parent queries work across suspension and restart. Extensions reading a returned Elsa entity should use `instance.WorkflowState.ParentWorkflowInstanceId`. The pinned provider’s top-level `instance.ParentWorkflowInstanceId` projection omits that value. Xin’s public execution tree uses the ledger. Recheck this workaround when changing Elsa versions.

## Installed configuration and inference bindings

The shell entry point delegates administration to the selected self-contained host. Tomlyn parses versioned operator configuration. Compiled modules declare configuration fields, defaults, credential references and validation through `IConfigurableModule`. A module binds its own options from `IConfiguration`. Protected credential values enter only the trusted service configuration and redaction registry.

The AI module registers named adapters through `INamedInferenceProvider`. Providers describe authentication, discovery, model capabilities and client construction. Adapters may validate activity-owned `providerOptions`; built-in connections accept the documented shared inference settings. A connection revision identifies its adapter, endpoint and credential reference. The grant key is `provider/NAME`. The bounded client cache leases one client per connection and model, and evicts idle clients. The Elsa activity records the resolved binding; the application ledger independently pins each connection revision used by a session. Neither admission nor accounting depends on the model discovery cache.

Native workflow resumes use Elsa 3.11's instance-locking runtime client with its local file lock provider. This serializes human and background-bookmark resumes before they load the same persisted instance. Xin remains a single-host SQLite server; no cluster service is required. See [the concurrency qualification finding](functional-refinement-review.md#concurrent-resume-defect-found-during-qualification).

## Execution history ownership

Xin owns first-class execution and occurrence records, while Elsa owns scheduling, working memory and durable engine state. Activity/tool budgets, session-mutation receipts and model-attempt correlation are independent of optional payload evidence. Native diagnostic history is disabled by default through the installed log-sink extension points; bookmarks, variables, workflow instances and background receipts remain enabled.

The [implementation report](execution-records-implementation.md) records the current consolidation and remaining consumer cutover. The [earlier native-history investigation](execution-history-investigation.md) is historical engineering evidence, not the selected public history architecture. Elsa Dapper has no shared cross-store commit transaction: persisted record observations, native checkpoint confirmation and operational settlement remain distinct.
