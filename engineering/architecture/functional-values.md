# Functional values

## Operational semantics

Successful typed values and operational outcomes are distinct. The public workflow graph carries named terminal outcomes, typed successful values, Failure and Cancelled separately.

## Binding invariants

- Optional property absence and explicit JSON `null` remain distinguishable.
- Lazy fallback bindings must not evaluate missing or irrelevant branches merely to propagate an earlier failure.
- Ordinary activities consume successful values; operational continuations are explicit where required.
- Native path termination is not a successful strict-join contribution.
- Parallel variable access must be conflict-free or rejected during publication.
- A cancellation request is an intent, not proof that a side effect was reversed or that an execution completed cancelled.

## Persistence

Operational envelopes persist with the native run value slots. Missing slots, successful `null` and unsuccessful operational values must survive restart and strict-join synchronization without erasing the logical type.
