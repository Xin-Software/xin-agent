# Fresh-schema Dapper experiment

The experiment branches from the optimized EF checkpoint `e62b6a9`. Elsa management and runtime use Dapper 3.11.0 and SQLite. Both executables retain slim hosting, workstation GC, conservation level 5, disabled dynamic PGO and the bounded workflow cache. The AI host retains lazy clients.

## Release measurements

Fresh, self-contained Linux x64 publishes ran on the same six-core Intel i5-8400 Fedora host using SDK 10.0.405 and runtime 10.0.16. Each process had a fresh private state directory. The harness enabled the bundled workflows and configured sixteen unused simulator profiles. It polled readiness, waited five minutes, ran deterministic work, inference, agent and pinned child work as applicable, then suspended a durable confirmation. CPU is the percentage of one core from seconds 60 to 300. Peak is the kernel high-water mark through suspension. Units are MiB except for startup in seconds. The four primary processes ran as a matched batch on a shared machine, so small timing and PSS differences have limited precision. Heap and committed sizes come from the 56th one-second sample in a separate dotnet-counters run.

| Host | Provider | Startup s | Ready RSS | 60 s RSS | 300 s RSS | 300 s PSS | Peak RSS | Idle CPU | Heap / committed | Publish |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Service | Optimized EF | 4.21 | 144.9 | 157.4 | 161.8 | 142.9 | 182.4 | 0.26% | 9.2 / 18.3 | 127.0 |
| Service | Dapper | 1.90 | 121.3 | 131.6 | 133.2 | 111.8 | 140.6 | 0.19% | 5.5 / 13.1 | 130.9 |
| AI | Optimized EF | 4.52 | 147.0 | 153.9 | 158.5 | 140.1 | 189.7 | 0.27% | 10.1 / 18.3 | 136.7 |
| AI | Dapper | 2.97 | 129.0 | 136.7 | 139.5 | 118.1 | 154.3 | 0.19% | 8.4 / 13.3 | 140.4 |

Two further starts per build exercised the real HTTP client against the local synthetic model server. Median wall-clock latency over 24 warmed runs per workflow includes admission, execution and HTTP polling.

| Workflow | Optimized EF ms | Dapper ms |
|---|---:|---:|
| echo | 23.4 | 12.4 |
| inference | 23.5 | 23.4 |
| agent | 23.4 | 23.4 |
| chain | 76.3 | 56.4 |

For the history test, each provider independently published 128 revisions through the authoring API. Restart took 2.25 s with EF and 1.01 s with Dapper. Readiness RSS was 142.8 and 116.2 MiB respectively. The Dapper package brings additional SQL client dependencies, including Npgsql and Microsoft.Data.SqlClient, which increases the uncompressed publish size. SQLite is the configured backend.

## Compatibility and qualification

Start with an empty `XIN_STATE`. Existing EF databases and suspended EF runs stay with the optimized EF executable. This branch rejects an EF database before running migrations. In a separate test with a real suspended EF workflow, both database files had identical SHA-256 hashes before and after refusal. Restarting the original EF binary then resolved the pending gate and completed the same run. The independent Xin ledger uses its existing SQLite implementation. [Operations](operations.md)

The native Elsa parent filter originally referenced a missing column. The branch adds a SQLite virtual column and index derived from the parent ID already stored in the serialized state. The independent probe queries the child through Elsa’s store over three processes. The service tests also check the parent lookup after completing a resumed child. The provider still omits the parent ID from the top-level entity property. Use the serialized workflow state or Xin’s execution tree for the parent. [Architecture](architecture.md)

Qualification covers the locked restore, Debug and Release builds, 24 unit tests, native Elsa and Agent Framework probes, authenticated transports, human input after restart, nested and parallel invocation, cancellation, grant enforcement, crash-boundary uncertainty, module authoring and both terminal clients. The linux-arm64 packages were cross-published. All runtime measurements are native x64.

## Reproduction

Publish each host from the EF checkpoint and this branch into separate empty output directories. Run the following against each publish. For the managed counters repeat with `--seconds 60 --counters /path/to/dotnet-counters` in place of `--no-counters`. For the core history test use `--revisions 128 --seconds 10`; for the AI latency test use `--simulator --seconds 5 --warm-runs 12`.

```sh
python3 scripts/measure-memory.py /path/to/publish/Xin.Agent.Service core.json --no-counters --warm-runs 12
python3 scripts/measure-memory.py /path/to/publish/Xin.Agent.AI ai.json --no-counters --warm-runs 12
```

[Measurement data](benchmarks/optimized-dapper-x64.json)
