# Qualification strategy

Qualification verifies implementation boundaries and recovery behavior rather than substituting benchmarks for correctness tests.

## Required coverage

- Clean Debug and Release builds with locked dependencies.
- .NET unit tests and release-configuration probes.
- Fresh Elsa SQLite persistence across multiple processes.
- Human bookmark and background bookmark resume after restart and hard termination.
- Native variables, loop scopes, strict joins and operational values.
- Managed and Custom Agent/Inference provider behavior.
- Tool approval, process isolation, workspace authority and network restrictions.
- Callable invocation, cancellation, nested children and consumed-result crash boundaries.
- Public API, web client and independent module authoring.
- Linux x64 and ARM64 package assembly and installer smoke tests.

The canonical entry point is `scripts/qualify.sh`. Framework-only and isolated boundary probes remain under `tests/qualification/`.

Historical qualification ledgers and raw measurements are not maintained here. Failed or resolved findings must be represented in current architecture documentation or GitHub issues.
