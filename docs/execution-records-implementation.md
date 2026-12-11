# First-class execution records

Status: implementation in progress. This direction supersedes the native-history ownership recommendation in `execution-history-investigation.md`; its source findings and measurements remain historical evidence. Baseline: `6460a25`.

## Ownership and cutover

Xin owns execution records. Elsa owns scheduling, invocation memory, bookmarks and durable engine state. Existing runs become executions, existing visits become occurrences, attempts become model invocations, and local-call/invocation receipts remain authoritative operations. No parallel history database or event-sourced reconstruction is planned.

Schema 5 rejects prior development databases. Preserve the old state directory for diagnosis and use a new empty state directory; do not delete state automatically. Native persistence and its format checks remain unchanged.

## Admission semantics

Activity budget charges preserve the existing policy: every admitted native pipeline activation counts, including bookmark resumption, background execution and owner resumption. This is deliberately not a count of distinct occurrences. A rejected activation does not charge; an admitted activation remains charged if its operation fails or is cancelled. A small per-execution counter replaces journal counting. Admission check and charge share one SQLite transaction; tree limits include descendants.

Tool budget charges use existing local-call and child invocation receipts. A local service call now also obtains a local-call receipt. Failed and cancelled admissions remain charged. Callable children charge only when admitted as tools, not deterministic Call Workflow. Repeated delivery of an existing child invocation does not charge again. Concurrent admission checks serialize through SQLite transactions.

Session mutations have a dedicated receipt keyed by execution and occurrence, committed atomically with the invocation's transactional session working value. Optional visit output is no longer the receipt. Model attempts contain their mandatory activity and occurrence identities even when prompt evidence is absent; concurrency and uncertainty queries use attempts directly.

## Consistency

Record persistence, native checkpoint confirmation and side-effect settlement are distinct facts. Activity completion is an observation, not proof of a native checkpoint. Operation receipts remain authoritative for safe recovery. No cross-database atomicity is claimed. Live record-change messages should follow their record transaction; transient progress is provisional. Reconnect retrieves bounded authoritative records instead of replaying a durable journal.

## Remaining stages

Consolidate visits and lifecycle into occurrences; add selected outcomes and functional provenance without reinterpreting value shapes. Project existing attempts, tool receipts, child receipts and interactions through an owner-authorized bounded query service. Separate payload capture and expiry from mandatory records. Replace REST/JSON-RPC inspection and Go inspection together. Remove journal reconstruction/replay only after its consumers have moved. Reduce native diagnostic sinks independently of mandatory bookmarks, variables, background receipts and engine state. Qualify retention, concurrency, recovery, client journeys and full packaged execution before claiming completion.
