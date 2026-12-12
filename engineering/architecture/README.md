# Current architecture

Xin Agent is a local, single-host workflow runtime composed of shared hosting and transport, Elsa workflow execution, Xin SQLite application state, resource tooling and an optional AI module.

## Responsibility boundaries

- Elsa owns workflow definitions, native scheduling, bookmarks, run variables and native checkpoint state.
- Xin SQLite owns execution records, sessions, admissions, invocation receipts, resource accounting and operational state.
- The application host owns authentication, transport, configuration and module composition.
- Module assemblies add typed activities and resources; they do not replace Elsa scheduling or the Xin application ledger.
- The tools module validates and dispatches registered tools under a workspace and resource grant.
- The AI module resolves providers and models, adapts provider protocols and owns Agent/Inference activity contracts.

## Persistence invariant

Elsa and Xin SQLite are separate stores. A single application transaction may update several Xin ledger rows, but it is not a shared transaction with Elsa's checkpoint. Correct recovery therefore distinguishes:

1. admitted application work;
2. persisted native Elsa state;
3. committed execution evidence;
4. confirmed side effects or external uncertainty.

No component may infer that a native checkpoint proves an external effect, or that a missing optional evidence record proves missing execution.

## Execution ownership

A session pins a published workflow revision. A run is one admission. A child run is independently executed and receives only explicitly declared callable inputs and intersected grants. Parent cancellation, child completion and external uncertainty remain distinct application states.

Native bookmark resumes are serialized by Elsa's instance lock. Xin permits no distributed or multi-host database coordination. Recovery uses the exact pinned revision and independent evidence rather than replay of a native diagnostic history.

## Extension boundaries

Extension modules implement `IXinModule`, register native activities and declare configuration and resource requirements. Public activity contracts remain schema-based and typed. Modules must not read or modify protected credentials or resource grants outside the host authority boundary.

The ElsA 3.11 Dapper persistence provider is pinned. Any Elsa upgrade requires qualification of SQLite migrations, parent-workflow IDs, bookmark resume, native variables and strict join behavior.
