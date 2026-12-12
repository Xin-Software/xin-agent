# Execution records

## Ownership

Xin owns public execution and occurrence records, not Elsa's native scheduling internals. Mandatory relationships and receipts remain separate from optional evidence. The application ledger records admissions, accounting, resource consumption, session visits and child invocation edges.

## Record semantics

- Record revisions are invalidation tokens, not an ordered durable event stream.
- A live or reconnecting client must fetch authoritative records after an invalidation.
- Native checkpoint observation, record persistence and external settlement are separate facts.
- Optional prompt, response and tool evidence may be unavailable, redacted, truncated or expired without changing execution correctness.
- Known server-secret redaction is not a general classification guarantee.

## Recovery

The owner, pinned workflow revision and invocation occurrence identify the work. Repeated deliveries require exact idempotency keys or stable visit identities. A consumed callback with no matching checkpoint result is uncertain, while the child and received evidence remain inspectable.
