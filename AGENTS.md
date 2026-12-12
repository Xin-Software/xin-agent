# Agent instructions

These instructions apply to implementation agents in this repository.

## Authoritative sources

1. Source code is the implementation authority.
2. `docs/` documents supported public behavior.
3. `engineering/` records durable internal architecture and invariants.
4. GitHub issues contain outstanding and proposed work.
5. Git history, release CI and closed historical artifacts provide provenance, not current requirements.

Do not use deleted or historical implementation reports to determine current behavior. Before changing execution, persistence, provider integration or public contracts, read the relevant `engineering/architecture/` document and the corresponding public reference.

Keep changes on the narrowest coherent scope. Public documentation must not expose private implementation details. Engineering documentation must distinguish implemented behavior, qualification evidence and known limitations.

Run the smallest relevant build or test first. Run `./scripts/qualify.sh` for framework, persistence, packaging or cross-module changes. Do not add an implementation plan or historical qualification report to the repository; use the PR description for the change summary.
