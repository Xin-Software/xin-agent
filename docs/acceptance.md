# Qualification record

## v0.1.0

The implementation includes a core service, optional AI service, native workflow definitions, local clients, systemd example and deterministic tests. Release evidence below refers to the Linux x64 test host. The release checklist remains open where a requirement has only partial evidence.

The fresh-schema Dapper experiment is recorded separately. [Dapper comparison and qualification](dapper-comparison.md)

## Architectural cleanup qualification

Linux x64 qualification uses the SDK pinned in global.json. Both hosts restored from NuGet.org into an empty package cache, built in Debug and Release and loaded the same native SQLite 3.53.4 library. Independent probes exercise Elsa bookmarks and typed values across three processes, Agent Framework tool calls and sessions, and a compiled module through the production editor. The invocation tests cover pinning, nested and parallel calls with one worker, tree cancellation, grant denial and an upgrade from pre-cleanup binaries.

The delivery fault test uses a qualification-only module to kill the process immediately after the SQLite receipt transaction commits. Before restart it compares the consumed receipt with the still-persisted Elsa bookmark. After restart it checks an uncertain parent, one delivery, one completed child and the original admission ID on retry. Agent tests distinguish a normal failed child from invalid contractual output.

The automated provider checks use local fixtures and simulators. Native ARM64 resource measurements and live external-service qualification remain open. Elsa's SQLite migration V3_5 contains a nontransactional operation. An interruption during that migration can require restoring the pre-upgrade backup.

| Criteria | Evidence and limitations |
|---|---|
| A01–A03 | Locked solution, framework qualification, restarted MAF session, imported version-pinned Elsa workflow, native high-level and explicit tool-loop runs. The explicit loop's tool is service_name. |
| A04–A05 | Reservations precede every model call, including MAF function-loop calls. Tests cover concurrent reservations, overshoot, missing usage, five sequential calls against a four-call budget, crash with an outstanding call, and zero calls at durable gates. Local workflow import bounds graph size. Authored backward routes use the same host activity and run-age limits. |
| A06–A08 | Registered skill metadata and pinned content, symlink rejection, denied paths/commands, bounded workspace writes, Bubblewrap subprocess isolation and exact-destination network sockets. The sandbox-enabled smoke requires unprivileged Linux user namespaces. Protection against modification also relies on deployment ownership and mounts. |
| A09–A11 | Real HTTP admissions and JSON-RPC share one queue. Twelve concurrent retries produce one run, changed payloads conflict, a second run finishes while the first waits, then a restored host resolves the original bookmark. |
| A12–A14 | The external fixture drops the first create reply. Its retry receives the same operation key. Status polling observes an external human-only checkpoint, local responses cannot grant it, and authoritative status/result retrieval completes the run. The source fixture covers signature rotation, source-scoped bearer auth, stale timestamps, wrong identity, changed payloads, identical receipts and delivery to a durable wait. Operator-requested upstream cancellation requires authoritative terminal status. External status can be incomplete and is labelled accordingly. |
| A15 | Full-lifecycle implementation. The original admitted run stays queryable throughout delegation. Detached continuation handoff is outside this implementation. |
| A16–A18 | SIGKILL and cold-copy restore, in-flight provider interruption, startup bookmark reconciliation, stable instance IDs, application and Elsa store migrations, process writer guard, scoped keys and principal-owned sessions. Ambiguous remote effects retain uncertainty. A complete power-failure matrix and the deployed backup/restore procedure require additional qualification. |
| A19–A21 | Core-only build excludes AI package references. Both executables publish self-contained for Linux x64 and ARM64. systemd unit, operations guide, versioned REST contract, native client and offline OpenAI transport probe are included. Native ARM64 measurements remain pending. |
| A22–A23 | The classifier, composed-agent and synthesis examples exercise model-selected registered resources, bounded fallback, a fresh reviewer and inference after fan-in. The chained example invokes a pinned child, and the original run owns the budget. Current examples use two model aliases and compiled or operator-granted tools. |
| A24–A25 | Durable journal and OpenTelemetry are independent. Tests inspect activity occurrences, resolved resources, usage during execution, and annotations. A native condition branches on remaining budget. Historical outcome queries are scoped and bounded. Run-scoped filters cover workflow version, UTC interval, resource ID, outcome, activity and event type. A bounded custom metric contract and an unavailable OTLP endpoint are exercised. |
| A26–A27 | Authenticated real WebSocket client submits, subscribes, disconnects and resumes at its last sequence across server restart while new events arrive. A real long-trace workflow forces a replay gap. The CLI backfills the missing events through paged trace reads and resumes without duplicate sequence numbers. Capacity, size, origin, initialization, deadline and cursor checks are implemented. The smoke suite sends malformed messages and pauses a slow reader during independent work. Sustained transport saturation remains unmeasured. |
| A28–A31 | Confirmation, choice, text and structured replies, independent operator authority, stale/conflicting replies, cancellation and idempotent response tests. Live MAF blocks before the tool, consumes the grant once, and is interrupted after process loss. An operator-authored workflow also suspends and restarts across a definition replacement. The original confirmation retains its operator requirement and a new admission uses the replacement text gate. |
| A32 | Queries are owner-scoped and metadata-only by default. Journal failure rolls back admission, cursors and history are bounded, and creation stops at configured or fixed capacity. Sensitive result/session content remains in private state and backups. Secret fixture submissions are rejected. A real SQLite page limit produces SQLITE_FULL and verifies admission rollback. Runner token rotation rejects the old credential, preserves run ownership, and permits progress with an unavailable exporter. Whole-volume exhaustion, including Elsa and WAL storage, remains an operational fault scenario. |
| L01 | User-verified live OpenAI smoke with `gpt-6-luna` in the `workspace-agent` workflow. The README turn completed with one file listing and one file read across three model calls (1,541 input tokens, 90 output). After closing and reopening the TUI, the user resumed the same session and asked which file had been summarized. The model answered `README.md` in one call (1,228 input tokens, 9 output) with zero tool calls. Counts are provider-reported usage for these two turns. Invoice cost was not measured. |
| L02–L03 | Live external-service and representative constrained ARM64 qualification remain pending. |

## Memory qualification

In the matched x64 run without diagnostic attachment, five-minute RSS fell from 182.9 to 158.0 MiB for core and from 187.9 to 163.6 MiB for AI. Both remain above the initial 125 MiB objective. The x64 memory suite measures fresh readiness, 60- and 300-second idle residency, proportional memory, managed counters, workload peaks and durable suspension. Separate runs exercise 128 historical revisions and first use of a loopback HTTP model. A one-entry workflow cache test replaces a suspended child’s definition repeatedly, inspects the original revision and resumes across restart. A counting inference provider tests discovery, failure isolation, concurrent first use and host disposal. A 512-revision restart and a real SDK loopback latency comparison supplement the idle samples. This earlier qualification used Elsa EF SQLite. [Measurements and compatibility evidence](performance.md)

## Historical Linux x64 release measurements

The sandbox-enabled suite used the published executable, temporary local storage, a loopback delegation fixture and two execution slots. Each RSS sample describes the service process. SQLite totals include WAL and shared-memory files. The resumed sample follows a restart and additional runs.

| Host | First ready | RSS at ready | RSS suspended | Idle CPU over 1 s | Resume and poll | SQLite at ready → resumed |
|---|---:|---:|---:|---:|---:|---:|
| Core | 2.654 s | 152.8 MiB | 162.6 MiB | 2.00% | 0.105 s | 2.0 → 7.7 MiB |
| AI with fixture | 2.948 s | 161.1 MiB | 170.4 MiB | 1.00% | 0.105 s | 2.6 → 9.2 MiB |

Both first-ready RSS samples exceed the provisional 150 MiB idle target. The later five-minute x64 study is recorded above. A representative native ARM64 run remains outstanding. The offline agent used two calls and the composed workflow used four. The fixture reports 24 input and 12 output tokens per call, including two cached input and one reasoning token. These counts verify accounting with deterministic data.

## Independent review

Review identified shared principal ownership, pending request discovery, input type errors, and missing suspended-state reconciliation. The service now scopes runs by credential, prioritizes pending interactions, accepts a run filter, validates numeric JSON types, and checks suspended Elsa bookmarks before readiness. HTTP and restart tests exercise these changes.

Subsequent review identified cancellation ambiguity, live-grant recovery after completion, session compatibility, external failure cleanup, validation preceding file-write intent, provider usage detail, and replay after default changes. Corresponding fixes include per-run cancellation tokens, terminal Elsa reconciliation, session workflow checks, a remote failure record, per-call intents, typed usage fields, and a submitted-request fingerprint. Review also identified a dispatch registration race, an age-limit race, uncharged local tools, mutable budget policy, and hidden proxy errors. Dispatch claims now outlive active registrations, run deadlines use admission time, local calls share the tool allowance, limits participate in the policy revision, and egress errors propagate.

## Reproducing the evidence

Run the complete suite as described in the [README](../README.md#run-the-qualification-suite). Set XIN_TEST_SANDBOX=1 on a non-root Linux host with Bubblewrap. The tests launch temporary loopback servers, keep credentials in memory, kill and restart service processes, and discard test state. The service suite prints readiness latency, resident memory, SQLite size, short-window idle CPU and resume latency. Measurements vary with hardware, OS cache and test workload. Short x64 process samples cannot establish the 1 GiB ARM64 engineering targets.

The OpenAI session smoke drives the Textual client through model selection, session-scoped attachment, a real SDK tool-call/result exchange, terminal usage, full host restart, a follow-up using restored conversation history, and a synthetic rate-limit response. It checks owner isolation, workflow grants and the absence of write tools from the read-only agent. The configured-host launcher and local cancellation also run in this test. The automated test uses a loopback simulator. The L01 row records the separate user-run live check.

## v0.2.0 installation and named connections

The native x64 administration qualification exercises first-run setup, repeated setup, legacy environment import, module-owned TOML settings, validation, precedence, credential ownership/mode checks, symlink rejection, simultaneous key updates, discovery, manual IDs, two accounts in one graph, scoped denial, editor selection, client eviction, key rotation and endpoint-change rejection. Discovery and inference tests use a loopback simulator. The installer qualification uses real release archives and a controlled user-manager substitute for update failures, service lifecycle and data preservation. A separate native systemd user-service check runs when a user manager is available. ARM64 release archives are cross-published; native execution and memory remain unqualified.

## Terminal UX qualification

The review started with the v0.2.0 release in an isolated home. The shipped approval example reached completion, but setup offered only OpenAI, service start returned immediately, and the editor required raw JSON for callable contracts and module settings. A failed config edit discarded the candidate. Operational status did not distinguish a stored key from a provider accepting it.

The updated Linux x64 installer and setup were exercised in fresh XDG directories. A local release mirror, foreground service and Textual driver completed installation through the first approved request in 7.3 seconds with cached client dependencies. Connecting through completion took 2.0 seconds. These are driver-paced measurements. Human reading time and network downloads are additional.

An interactive provider wizard registered local Ollama with three entries (connection name, type and endpoint). Model discovery listed four local models. Using the conversational template, selecting a discovered model and publishing took 1.5 seconds under the terminal driver. A real turn through the locally installed `qwen2.5-coder:7b` returned “Ready.” The captured 108×35 editor shows a validated deterministic draft. [Terminal capture](images/workflow-editor.svg)

Regression coverage includes typed independent-module properties, nested callable schemas, template publication, renaming and archiving a session, connection loss, bounded readiness, update checks, newer schema rejection, shared credential removal and recovery of invalid config edits. The 80×24 client test exercises keyboard selection and operator authorisation. OpenAI authentication and model settings use a local HTTP test endpoint. Installer tests use a user-manager test double for lifecycle faults and a separate native systemd unit for sandbox readiness.

A separate upgrade used the original v0.2.0 installation from the journey review. After activating v0.2.1 and starting its service, the completed approval retained its original run ID, session ID and state. The configuration and credential files compared byte-for-byte equal and the v0.2.0 binary remained available. The measured headless comparison is in [performance](performance.md#terminal-ux-candidate-measurements).

## Independent client qualification

The 0.3.0 Linux x64 directory bundle was installed from a checksummed release mirror in an Ubuntu 24.04 container without Python, uv, .NET or a Xin server. Native PTY tests launched the packaged connection manager, conversations and operator unlock view. The current client negotiated protocol 1 with a 0.3.0 server and the previous 0.2.1 executable. Connection tests covered a private CA, certificate rejection, invalid credentials, local discovery, offline profile editing, restart during a pending approval, session recovery, capability checks and isolation across two servers.

Installer tests covered a specific release, repeat installation, update checks, synthetic upgrades, unavailable downloads, invalid checksums, unsafe archive members and removal. The combined installer test removed each application independently and verified surviving data. The full server suite passed on Linux x64 with sandbox qualification enabled. Native ARM64 client build and execution are required in CI before publishing. Local ARM64 server archives were cross-published.

The standalone distribution uses a PyInstaller directory bundle with a locked CPython 3.12.15 build environment. In three warm-filesystem native x64 launches, the connection manager first appeared in 0.44–0.47 seconds at approximately 47 MiB RSS. An experimental one-file build took 0.52–0.54 seconds and extracted the runtime at each launch. The x64 release archive is approximately 16.8 MiB and occupies approximately 39.6 MiB unpacked. These measurements cover the first visible frame in an 80×24 PTY. [PyInstaller packaging modes](https://pyinstaller.org/en/stable/operating-mode.html)

The [tool platform qualification](design/tool-platform.md#implementation-and-qualification) records the deterministic, live Ollama, Chromium and Linux process results. Follow the [tool tutorial](tools.md) to reproduce the registration and execution journey.
