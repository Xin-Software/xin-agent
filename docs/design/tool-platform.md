# Tool platform decisions

Reviewed main at 0371313. The host composes local tools before the optional AI module. The tool resources, block scope intersection, SQLite local-call ledger and sealed host policy already govern named commands. Callable tools have a separate, durable delivery path through Elsa bookmarks. Sessions currently identify flat attachment directories. Agent Framework already dispatches model function calls.

* Describe process tools on existing resources and reuse the bounded CallValue schema used for callable workflows. Each implementation owns its dispatch. A synchronous process never waits on an Elsa bookmark.
* Bind an explicitly selected function in the existing Agent Framework adapter. Deterministic invocations use the same checked implementation and ledger. No execution or test endpoint accepts executable paths.
* Snapshot operator-selected package bytes at registration. Include manifest and implementation bytes in the resource revision. The existing admitted policy digest detects changes on restart. Fingerprint the selected system executable. Linked libraries, runtime packages and external services remain environment dependencies.
* Start packaged processes with empty environment, isolated networking, read-only system runtime, ephemeral working directory and either no workspace or a bounded read-only snapshot. Native write tools resolve the managed directory with Linux file descriptors and require an additional write grant.

## Implementation and qualification

The tool catalogue is a projection of the host's authorised resources. Native and process-backed tools implement IRegisteredTool. A function declaration, the deterministic Invoke Tool block and an operator test session consume that contract. Callable workflow descriptors carry the existing workflow revision binding. Elsa still owns suspension and result delivery, and Microsoft Agent Framework still owns ordinary model tool dispatch. An authored workflow can delegate an approval-required operation by exposing an Invoke Tool block inside a callable workflow.

The service ledger owns selected-workspace revisions, write reservations, approval receipts, artefacts and invocation evidence. Registrations live outside workspaces in operator-managed storage. The process boundary uses Bubblewrap, fixed executable identities, a cleared environment, isolated networking, bounded work snapshots and explicit grants. The web client discovers schemas and submits normal executions over the public protocol. Terminal workflow authoring remains inactive. [Operator tutorial and protocol](../tools.md)

### Evidence on Linux x64

| Journey | Evidence |
|---|---|
| Registration | A script containing a registration sentinel was validated and replaced without running it. Invalid contracts, nonexistent executables, undeclared protocols and network permissions were rejected. Changed package files after registration did not change the running implementation. |
| Deterministic tools | The service ran a Python statistics package, a normal system executable, a packaged entry point and a structured process request. The file-processing design read the unnumbered content of a workspace file, invoked word count and retained its result. |
| Authoring | Chromium exercised discovery, integer-array entry and actual operator test execution. The separate browser journey authored, validated, published, submitted, approved and inspected workflows. [Captured tool test](../../clients/web/docs/registered-tool.png) |
| Scope and failure | Tests covered missing grants, write denial to a read-only principal, parent-relative and absolute paths, symbolic and hard links, patch conflicts, output schema rejection, timeouts, process cancellation, capped previews and artefact paging. |
| Approval recovery | Qualification killed the service after it consumed approval and started the tool. On restart the execution became uncertain. The ledger contained exactly one tool start and the stale bookmark could not dispatch the operation again. |
| Context and streaming | An HTTP provider fixture forced whole-turn compaction. The first and latest turns survived and the intermediate turn disappeared from the model request. A split streaming reply produced one settled provider attempt and a transient SSE preview. Credential-prefix and stale-attempt handling have dedicated coverage. |
| Live Ollama calculation | qwen3.5:4b called the registered Python tool and reported mean 5 and median 3 for [2, 3, 10]. One measured run used two calls, 689 input tokens and 253 output tokens. |
| Live Ollama workspace repair | The ordinary Agent listed files, read, searched, patched and invoked the verifier. A measured streaming run took 45.82 seconds, seven provider calls, 8,137 reported input tokens and 764 output tokens, all settled. An independent rerun of the fixture test exited zero in 67 ms. The analyst's original note was preserved. |
| Live inspection and authority | A separate read-only agent inspected the function. An agent invoking the approval wrapper waited for an operator, then returned a word count of 2. After a server restart the read-only session retained its selected workspace and recalled the earlier project label. |
| Independent review | The qualification service published the reviewer, resolved its actual revision, then validated and published the parent design. The reviewer has only its provider grant. Its composition has not been qualified end-to-end with a live reviewer. |

The complete local scripts/qualify.sh run passed on Linux x64, including 26 unit tests, Elsa and Agent Framework qualification, module authoring, administration, registered tools, x64 and ARM64 release packaging, installer checks and the native systemd user sandbox. The Go race tests, graph tests, Chromium journeys and independent web installer also passed. ARM64 packaging was cross-compilation.

The deterministic fixture separately observes a failing verification before patching and a passing verification afterwards. That sequence establishes the command result contract. The live coding measurement establishes one successful model-driven repair; model-selected actions vary between runs.

### Footprint

Native Linux x64, Fedora 45, Intel Core i5-8400, .NET SDK 10.0.405. The working tree was based on 34f6681. The three self-contained Release hosts used independent temporary state, fixture inference, detached runtime counters and a warm filesystem cache. They ran concurrently on a shared machine. CPU is CPU time between readiness and the 60-second sample as a percentage of one core. PSS reflects shared mappings. These are observations of the implementation, without an isolated before/after control.

| Host | Startup | Ready RSS | 60 s RSS | 60 s PSS | Idle CPU | Suspended RSS |
|---|---:|---:|---:|---:|---:|---:|
| Core | 1.25 s | 123.2 MiB | 131.1 MiB | 109.4 MiB | 0.72% | 143.4 MiB |
| AI | 1.57 s | 127.7 MiB | 135.7 MiB | 75.4 MiB | 0.70% | 153.2 MiB |
| AI with calculation tool registered | 1.56 s | 133.3 MiB | 138.0 MiB | 77.5 MiB | 0.70% | 150.3 MiB |

For 10 isolated word counts, median time inside the process runner was 6.0 ms. Median time from admission until the test observed completion was 52.4 ms with a 50 ms polling interval. Three Python verification calls reached 25.2 MiB maximum sampled aggregate descendant RSS. Shared pages can be counted more than once in that sum. The interpreter exits after each invocation. The web executable was 17,179,686 bytes. Chromium qualification measured its backend at 3.6 ms to listen, 10.3 MiB idle RSS, 18.5 MiB authoring and 18.8 MiB monitoring. Browser and inference-provider memory are separate.

Reproduce using scripts/measure-memory.py with --seconds 60 --no-counters; add --tool-package examples/tools/calculate-statistics for the registered case. XIN_TOOL_METRICS=1 enables the sandbox sample in tests/registered_tools.py. XIN_QUALIFY_OLLAMA_MODEL selects a real model for the optional live journeys. [Memory benchmark instructions](../performance.md)

### Compatibility and limits

- Installation adds SQLite tables to the application ledger. Elsa's Dapper schema, existing workflow formats and historical activity identifiers remain supported. Authoring and previews are capability-negotiated. A changed host resource policy may require intervention for already admitted work. Drain executions before replacing packages or upgrading an installation that uses the historical attachment resources.
- The supported workspace is a service-managed filesystem tree. It is bounded to a small snapshot for process execution. There is no concurrent external writer guarantee or writable bind mount of an arbitrary host repository. Large repositories, transitive runtime dependencies and aggregate memory limits across a process tree remain deployment considerations.
- Native direct invocation of an approval-required package from an Agent fails closed. Expose the operation through a callable workflow to obtain a durable approval wait. The CLI supports retirement and explicit operator archiving of inactive snapshots. It does not automatically garbage-collect old revisions.
- Context compaction uses whole-turn omission. The host keeps the existing bounded session history and conservative token reserves. No model-generated summary, external retrieval service, general package manager or task-plan subsystem is part of this change. Streaming clients must handle missing previews and rely on durable evidence for the outcome.
- Linux ARM64 is cross-published. Native ARM64 execution, Bubblewrap behaviour on the intended Pi kernel and target-device resource measurements remain outstanding. The timings above do not include a standalone context-compaction microbenchmark.
