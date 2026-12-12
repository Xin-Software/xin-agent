# Elsa port investigation

Isolated behavioural probes for the installed Elsa 3.11.0 packages. These fixtures investigate native semantics and intentionally include cases that Xin should reject during publication. They are separate from production execution code and are not wired into the release qualification suite.

Run from the repository root with the .NET 11 SDK pinned by global.json and Python 3.

```sh
python3 tests/qualification/ElsaPorts/run.py
```

The runner builds the fixture, uses fresh temporary SQLite databases, and runs each mode in seven separate processes for each of two bookmark completion orders. It checks 41 scenarios per mode/order combination and retains observations.jsonl and the databases in the printed temporary directory. A nonzero exit indicates a build, execution or assertion failure.

The native Event activities model durable waits. They do not exercise Xin human-interaction authority or UI. Host shutdown between steps is orderly. The fixture leaves Flowchart.UseTokenFlow at its package default of false and selects execution mode through DI options.

These probes are intentionally separate from production execution code. They do not replace the release qualification suite or document a public contract.

The extended probes use native FlowFork and FlowDecision with Stream, Cascade, Merge, Converge and Race metadata. They include nested conditional parallelism, unrelated waits and fresh Flowchart bodies inside native For iterations. ScopeProbe exercises the actual Xin RunStore scope implementation separately from Elsa scheduling, including its current repeated-visit intersection limitation.

The targeted cancellation scenario cancels one native context twice after restart and checks bookmark removal, unrelated/later work and the unchanged CLR token. PresenceProbe checks that native declaration alone cannot distinguish unassigned from explicitly null. These are bounded native API probes, not the proposed durable source/subscription implementation.

The operational completion experiment publishes an internal Cancelled value, completes normally, waits at native strict Join and consumes the persisted value after restart. It verifies token completion and consumer bypass, not interruption of a running external operation.

## Native memory investigation

`python3 tests/qualification/ElsaPorts/memory_run.py /tmp/native-memory.json`

Builds Release, runs thirteen native variable workflows in four processes, and
SIGKILLs each process after its committed stage. Verifies successful/operational
cases, missing values, multiple outputs, strict joins, three fresh loop scopes,
and concurrent background receipt publication. The fixture uses native instance
locking, matching current production. The optional JSON output includes state
and SQLite sizes, process RSS and startup-inclusive wall times.

`memory-start DIRECTORY` and `memory-resume DIRECTORY` can also be run directly
against the Release ElsaPorts binary for debugging (without the hard-kill driver).
Use a fresh directory for start. Three resume passes finish the loops and joins.

The prototype leaves production storage unchanged. Its background adapter uses
one JSON-text receipt per operation because the native object-typed receipt path
cannot round-trip the strict generic union unchanged. See
the native Elsa variable semantics and Xin production persistence decisions in
the [architecture documentation](../../../engineering/architecture/native-memory.md).

Run `XIN_NATIVE_DRIVER=strict python3 tests/qualification/ElsaPorts/memory_run.py` from the repository to exercise the production operational-variable driver through SQLite and hard restarts. Omit the variable to retain the default Elsa comparison.
