# Release host memory measurements

Measured on 9 December 2026. The baseline is commit `3cd6ba02391b40d74bdbbaf6ada3317201a2aa6a`. Both hosts are self-contained Linux x64 Release publishes, built with SDK 10.0.405 and runtime 10.0.16. The machine was an Intel Core i5-8400 with six logical CPUs and 47 GiB RAM, running Fedora 45 and kernel 7.3.6-300.fc45.x86_64. These processes ran on a shared development machine with a warm OS file cache. ARM64 publishes were cross-built.

This page records the optimized EF baseline. The fresh-schema Dapper branch has a separate [comparison](dapper-comparison.md).

Registered tool, process sandbox and web-client measurements are recorded in the [tool platform qualification](design/tool-platform.md#footprint).

## Production results

This matched comparison started the baseline and shipped versions of both hosts in the same batch, with runtime diagnostics detached. RSS and PSS are shown together in MiB. Peak is the high-water mark through the suspended confirmation. CPU is the percentage of one core during the settled idle window.

| Host | Build | Startup s | Ready RSS / PSS | 60 s RSS / PSS | 300 s RSS / PSS | Peak RSS | Suspended RSS / PSS | Idle CPU |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| Service | Baseline | 4.04 | 150.3 / 100.6 | 163.7 / 113.2 | 182.9 / 163.2 | 199.5 | 199.5 / 176.2 | 0.70% |
| Service | Shipped | 3.69 | 144.8 / 96.8 | 153.8 / 105.2 | 158.0 / 139.1 | 178.7 | 178.7 / 156.1 | 0.26% |
| AI | Baseline | 4.24 | 158.1 / 95.4 | 172.1 / 108.8 | 187.9 / 168.8 | 213.2 | 213.2 / 190.4 | 0.69% |
| AI | Shipped | 4.08 | 148.6 / 90.5 | 158.0 / 109.4 | 163.6 / 144.9 | 193.4 | 193.4 / 171.1 | 0.23% |

Neither host reached the 125 MiB five-minute target. A separate sequential AI baseline/candidate run with counters attached measured 195.6 → 163.0 MiB at 300 seconds. Some qualification and screening processes overlapped these runs, so small differences in PSS, startup or latency should not be attributed to a single change.

## Method

Each host gets private temporary databases, one execution slot, the bundled workflows enabled, loopback Kestrel and identical admission inputs. The AI host has two fixture aliases and sixteen configured but unused OpenAI simulator profiles. No request leaves loopback. Startup includes first-run migrations and import up to a successful readiness response, polled every 25 ms. At 60 and 300 seconds the host has received no work. The harness then runs echo, single inference, agent, pinned child invocation and a durable confirmation on AI. Core runs echo and confirmation. The final sample is two seconds after suspension.

RSS and PSS come from the service PID’s Linux smaps_rollup. Peak is the kernel’s process-lifetime VmHWM through the suspended sample. CPU is the change in user plus system time between 60 and 300 seconds as a percentage of one core. Publish bytes include the complete uncompressed application directory. External dotnet-counters 10.0.750501 attaches after readiness and samples System.Runtime once per second. Heap and committed sizes use the 296th sample (just before the workload) and convert decimal MB to MiB. GC heap size is an allocation snapshot. PSS depends on other processes mapping the same files.

From the repository root, run the same harness against separate baseline and candidate publish directories. A baseline checkout can use the harness from the candidate checkout. The Linux host requires a writable temporary directory and permission to attach .NET diagnostics.

```sh
dotnet tool install --tool-path /tmp/xin-counters dotnet-counters --version 10.0.750501
dotnet restore Xin.Agent.slnx --locked-mode
dotnet publish src/Xin.Agent.Service -c Release -r linux-x64 --self-contained --no-restore
dotnet publish src/Xin.Agent.AI -c Release -r linux-x64 --self-contained --no-restore
python3 scripts/measure-memory.py src/Xin.Agent.Service/bin/Release/net11.0/linux-x64/publish/Xin.Agent.Service core.json --counters /tmp/xin-counters/dotnet-counters
python3 scripts/measure-memory.py src/Xin.Agent.AI/bin/Release/net11.0/linux-x64/publish/Xin.Agent.AI ai.json --counters /tmp/xin-counters/dotnet-counters
```

The harness writes raw KiB, CPU seconds and per-workflow timings to JSON, alongside the runtime counter CSV and host log. The repository includes the stage samples behind the tables. [Measurement data](benchmarks/linux-x64-2026-12-09.csv) To exercise older revisions, add `--revisions 128 --seconds 60` with websocket-client 1.9.0 installed. For HTTP provider first-use and repeated execution, add `--simulator --seconds 5 --warm-runs 7` to the AI command.

## Individual changes

The screening runs below used separate publishes of the baseline with one change at a time. Some processes ran concurrently. Startup, residency and short workflow timings vary appreciably between runs. The pre-PGO row is the integration build before changing the runtime JIT settings. A separate matched comparison used the release settings and disabled instrumentation for the headline process measurements. All memory and size columns are MiB, startup is seconds, CPU is percent of one core. The lazy provider change applies only to AI.

### Core executable

| Optimisation | Ready RSS | 60 s RSS | 300 s RSS | Peak RSS | Heap | Committed | Startup | Idle CPU | Publish |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Baseline | 152.7 | 170.0 | 195.7 | 210.2 | 11.8 | 18.3 | 2.48 | 0.68 | 127.0 |
| Dapper, fresh DB only | 125.2 | 136.2 | 144.8 | 152.9 | 6.4 | 13.6 | 1.29 | 0.39 | 130.9 |
| Slim hosting | 149.5 | 165.6 | 187.1 | 200.7 | 11.4 | 18.3 | 2.60 | 0.68 | 127.0 |
| GC conservation | 151.1 | 170.3 | 192.4 | 205.4 | 11.6 | 18.3 | 2.46 | 0.69 | 127.0 |
| Explicit Elsa features | 152.4 | 167.4 | 187.7 | 202.2 | 9.6 | 18.3 | 2.58 | 0.68 | 127.0 |
| Bounded cache | 152.6 | 168.7 | 182.7 | 196.6 | 11.8 | 18.3 | 2.42 | 0.69 | 127.0 |
| Combined before PGO change | 148.5 | 161.8 | 175.6 | 190.4 | 9.3 | 17.2 | 2.65 | 0.70 | 127.0 |
| PGO change alone | 148.3 | 159.0 | 164.3 | 185.1 | 12.2 | 18.2 | 3.05 | 0.30 | 127.0 |
| Shipped combination | 144.1 | 156.8 | 163.1 | 183.3 | 10.4 | 18.2 | 2.90 | 0.30 | 127.0 |

### AI executable

| Optimisation | Ready RSS | 60 s RSS | 300 s RSS | Peak RSS | Heap | Committed | Startup | Idle CPU | Publish |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Baseline | 157.9 | 170.9 | 184.3 | 209.7 | 12.4 | 17.9 | 2.87 | 0.70 | 136.7 |
| Dapper, fresh DB only | 138.1 | 151.6 | 159.7 | 177.4 | 6.4 | 17.6 | 1.62 | 0.39 | 140.4 |
| Slim hosting | 155.4 | 168.4 | 183.9 | 207.8 | 12.4 | 17.9 | 2.96 | 0.71 | 136.7 |
| GC conservation | 158.7 | 171.3 | 193.9 | 219.8 | 12.7 | 18.3 | 2.82 | 0.74 | 136.7 |
| Explicit Elsa features | 160.6 | 177.6 | 189.8 | 217.4 | 9.2 | 17.9 | 3.32 | 0.54 | 136.7 |
| Bounded cache | 161.0 | 176.5 | 188.9 | 213.3 | 11.5 | 17.7 | 2.81 | 0.65 | 136.7 |
| Lazy clients | 152.9 | 166.2 | 187.1 | 210.7 | 10.0 | 18.3 | 2.76 | 0.71 | 136.7 |
| Combined before PGO change | 155.3 | 182.3 | 196.8 | 221.4 | 9.3 | 19.7 | 3.42 | 0.53 | 136.7 |
| PGO change alone | 156.7 | 166.0 | 171.7 | 201.2 | 11.1 | 18.2 | 3.33 | 0.26 | 136.7 |
| Shipped combination | 146.2 | 155.3 | 160.0 | 193.1 | 9.3 | 17.6 | 3.33 | 0.30 | 136.7 |

A paired runtime experiment disabled dynamic profile-guided optimisation (PGO) in otherwise identical integration builds. Core 300-second RSS moved from 186.4 to 160.3 MiB and AI moved from 186.4 to 160.0 MiB. Idle CPU fell from 0.75% to 0.30% on core and from 0.74% to 0.30% on AI. The median of nine warm AI child invocations moved from 81 to 73 ms. The hosts therefore ship with dynamic PGO disabled and tiered compilation enabled. An operator can enable PGO for a CPU-intensive deployment. A .NET 10 JIT-disassembly probe confirmed the environment override restores instrumented tier 0 and profile-guided tier 1. [Runtime options](https://learn.microsoft.com/en-us/dotnet/core/runtime-config/compilation#profile-guided-optimization)

The GC-only screen recorded two generation-0 collections and zero generation-1 or generation-2 collections on each host during the settled idle window, matching baseline. AI first inference, agent and child workflow latencies were 105/168/192 ms at baseline and 95/180/192 ms with conservation. The results give little evidence of a standalone RSS benefit from conservation level 5. The shipped default has an operator override.

## Historical revisions and provider first use

After 128 successive publications of an eight-input workflow, a core restart took 2.77 s and 164.8 MiB RSS at readiness at baseline. With bounded revisions it took 2.43 s and 147.3 MiB in the combined build. At 60 seconds RSS was 184.0 and 173.1 MiB respectively. With the isolated cache change, increasing the history from 128 to 512 revisions kept readiness RSS at 150.9 MiB in both runs. At 512 revisions the original core took 3.70 s and 186.4 MiB to reach readiness, compared with 2.35 s and 150.9 MiB with the cache change alone. The durable store retained all revisions. The application cache has an entry bound even across further publications. The allocator, active executions and Elsa infrastructure still determine process RSS.

Two additional paired AI starts used the real Ollama Chat Completions adapter against a synthetic loopback responder. With sixteen additional unused profiles, startup RSS went from 158.2–161.6 to 149.8–153.9 MiB. First inference took 235–253 ms at baseline and 240–258 ms in the pre-PGO integration build with lazy clients. Immediately after that request RSS was 175.7–180.4 and 171.0–177.4 MiB respectively. Across fourteen warmed runs of each workflow, median end-to-end latencies (baseline → combined) were 33.8 → 25.7 ms for echo, 35.0 → 37.2 for inference, 34.5 → 35.6 for agent and 88.2 → 100.0 for the callable workflow. These include HTTP admission and up to one 10 ms polling interval. These were intermediate measurements before disabling dynamic PGO.

Two further runs per build exercised the final runtime settings with the HTTP simulator and no diagnostic attachment. They included 50 warm requests per workflow per build. Median latencies in milliseconds were:

| Workflow | Baseline | Shipped settings |
|---|---:|---:|
| Echo | 24.7 | 28.2 |
| Inference | 34.1 | 28.0 |
| Agent | 34.1 | 27.9 |
| Pinned child | 86.9 | 78.2 |

First HTTP inference took 250–251 ms at baseline and 242–252 ms with the shipped configuration. AI ready RSS was 157.9–161.4 versus 144.0–145.9 MiB. After first HTTP inference it was 174.2–176.4 versus 166.4–167.6 MiB. The simulator measures client and framework overhead. A running model server has its own memory and compute requirements. Long-running CPU-bound custom activities may benefit from adaptive JIT optimisation and should compare both settings.

## Persistence decision

The isolated baseline build changed the management and runtime stores to Elsa.Persistence.Dapper 3.11.0, used SqliteDbConnectionProvider for elsa.db and ran the provider’s migration assembly with FluentMigrator.Runner.SQLite 8.0.1. It worked on fresh state, including a callable child and a suspended confirmation. The experimental publish removed the Entity Framework libraries, improved readiness and RSS, and added about four MiB to each publish. The EF and Dapper migrations have different histories and representations of workflow state. Starting the prototype on a disposable copy of an EF database containing a suspended workflow failed on a duplicate IsSystem column. In the pinned Dapper store, a parent-instance filter refers to a field absent from its record and instance mapping. An offline conversion would also have to prove bookmark, execution, version and parent-query equivalence. [Pinned store source](https://github.com/elsa-workflows/elsa-core/blob/7383ba9312889e89f39bd2d14ef688f9434d6f11/extensions/src/persistence/Elsa.Persistence.Dapper/Modules/Management/Stores/DapperWorkflowInstanceStore.cs) · [Provider setup](https://docs.elsaworkflows.io/guides/persistence/dapper-setup)

The optimized baseline retained Elsa EF SQLite and the independent Xin SQLite ledger with their existing schemas. There is no database conversion step in this release. The production dependency reduction is the Elsa umbrella package. The EF integration still brings its transitive dependencies. Uncompressed package sizes were effectively flat.

## Qualification

The locked solution restored, built in Debug and Release with zero compiler warnings and passed all 22 unit tests. The sandbox-enabled qualification suite passed the independent Elsa and Agent Framework probes, host isolation, service integrations, nested and parallel invocation, operator authoring, Textual clients, SDK simulators and independent module authoring. Tests exercised both a same-build restart and an upgrade from the baseline binaries, including the consumed-result crash boundary. During qualification, a final TUI polling reply raced screen teardown. The client now stops updating the closed application, and the editor test waits for a completed render before exiting. Both hosts were published and packaged for linux-x64 and linux-arm64. [Acceptance record](acceptance.md)

## Native ARM64 qualification

On a Pi 3 with a 64-bit OS, run baseline and candidate on the same SD card or SSD, with the same power supply, cooling, runtime and slot count. Compare at least three alternating starts of each executable, retaining the JSON and CSV. Include the 128-revision restart, a session waiting for input across restart, warm callable latency, system swap activity and thermal throttling. No native ARM64 RSS, latency or capacity result is available from this x64 run.

## Installed-mode measurements for v0.2.0

One native Linux x64 first-run sample per profile, fresh private data and no configured provider, 25 ms loopback readiness polling. The v0.1.0 self-contained binaries used the legacy environment entry point. The v0.2.0 binaries used `--admin run` with setup-generated TOML and credentials. Setup and download time are excluded. The four processes remained idle through their respective 60-second samples.

| Profile | First readiness, v0.1 → v0.2 | RSS at readiness | RSS after 60 s |
|---|---:|---:|---:|
| Core | 0.87 → 0.98 s | 115.1 → 117.3 MiB | 125.6 → 127.8 MiB |
| AI | 0.92 → 0.95 s | 115.8 → 119.0 MiB | 126.0 → 129.3 MiB |

A separate run of `scripts/measure-memory.py BINARY OUTPUT --seconds 60 --no-counters` against the AI release, using the same legacy fixture workload on both versions, measured readiness at 1.25 → 1.32 s and 60-second RSS at 133.8 → 134.3 MiB. These single samples are directional. Process scheduling and shared page residency vary. Native Raspberry Pi memory and startup measurements remain outstanding.


## Terminal UX candidate measurements

Linux x64, self-contained Release publishes, fresh temporary state, workstation GC and the standard fixture workload. The existing benchmark sampled each process at readiness and after 60 idle seconds before submitting workflows. Baseline revision `d05c3a2` had one sample per profile. The UX candidate had two. Idle CPU is process CPU time divided by the 60-second interval on one logical core. Other qualification jobs shared the machine. The CLI and editor ran in separate processes. [Raw benchmark results](benchmarks/terminal-ux-x64.json)

| Host and build | Ready RSS (MiB) | 60 s RSS (MiB) | Startup (s) | Idle CPU (%) |
|---|---:|---:|---:|---:|
| Service v0.2.0 | 122.3 | 133.1 | 0.96 | 0.70 |
| Service candidate-1 | 123.0 | 133.1 | 0.99 | 0.72 |
| Service candidate-2 | 122.1 | 133.0 | 1.00 | 0.73 |
| AI v0.2.0 | 127.1 | 135.3 | 1.20 | 0.68 |
| AI candidate-1 | 127.5 | 135.6 | 1.20 | 0.67 |
| AI candidate-2 | 126.9 | 135.3 | 1.21 | 0.70 |

Settled RSS differed from baseline by at most 0.3 MiB. These samples support a small observed difference on this workstation. Native ARM64 startup, working set and idle CPU remain unmeasured.

## Independent terminal client

The 0.3.0 x64 standalone connection manager reached its first visible frame in 0.44–0.47 seconds with about 47 MiB resident. The client runs only on demand. At 60 seconds the headless core and AI servers used 133.1 and 135.0 MiB RSS respectively, versus roughly 133 and 135 MiB before the client split. Readiness took 0.97 and 1.23 seconds in the sequential run. Native ARM64 measurements remain open. [Benchmark data](benchmarks/standalone-client-x64.json)

## .NET 11 intrinsic functional workflows

The final typed-only candidate was measured against the framework-only .NET 11 baseline using the same Debug fixture harness. Median startup was 925 ms, readiness RSS 128,036 KiB, validation 1.47 ms, binding discovery 2.02 ms and the construction workflow including polling 103.15 ms. The baseline was 976 ms, 127,708 KiB, 1.50 ms, 1.80 ms and 102.98 ms respectively. These small unpaired samples do not establish statistical significance.

The separate typed tool workload recorded 24.13 ms publication and 64.66 ms complete invocation; cooperative native background cancellation recorded 352.71 ms request-to-produced-Cancelled, including durable native delivery. See [the final engineering report](functional-workflow-report.md#performance) for sample counts, ranges, raw artifacts and measurement limitations. Historical measurements above describe their original releases and workloads, not current acceptance thresholds.
