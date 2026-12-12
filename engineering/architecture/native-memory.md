# Native memory and persistence

## Decision

Elsa native variables are authoritative for run values and native working memory. Xin SQLite owns session variables, admitted callable inputs and execution evidence. A run does not keep a second mutable copy of Elsa working values.

## Invariants

- Missing values, explicit JSON `null` and successful values are distinct.
- Native turn commits persist run variables, declarations and operational continuations together.
- A persistence adapter must reject malformed or incompatible state fail-closed.
- Session mutation and its visit receipt must be atomic in the Xin ledger.
- A restart restores the pinned workflow revision and resolved declarations.
- Model and tool side effects retain their existing reservation, receipt and uncertainty paths.
- Development state from pre-native formats is not migrated automatically.

## Recovery

Elsa checkpoint state and Xin ledger observations are deliberately independent. Native checkpoint restoration does not erase or replace Xin evidence. A delivery or callback consumed in one store but not yet reflected in the other is classified by the application as uncertain and remains inspectable.

## Qualification

Qualification must cover process restart, hard termination, strict joins, loop scopes, concurrent bookmark resumes and corrupt persisted state. Native diagnostic history is not evidence that a checkpoint commit and application settlement completed atomically.
