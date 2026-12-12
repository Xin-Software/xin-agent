# Independent web client engineering report

Historical report for the December 9 client. Journal/replay and compatibility descriptions below are superseded by [execution records](../../../docs/execution-records-implementation.md). Current clients require execution-records and reconcile authoritative snapshots.

Qualified on 9 December 2026 on Fedora Linux x64, kernel 7.3.6, Intel Core i5-8400. The starting repository revision was `2ebf77e`. The local packaging exercise used version `0.3.1` for the candidate and a synthetic later version for update testing. These versions were not published by this exercise.

## Implementation

| Area | Implementation |
|---|---|
| Application | A standalone Go module serves embedded HTML templates, HTMX, Bulma, Drawflow and application assets through a loopback HTTP listener. The web client builds independently of the server. |
| Connections | Named XDG TOML profiles support add, edit, rename, test, default selection and removal. Each workspace URL includes its server and authority. Switching cancels outstanding subscriptions and clears the unlocked operator credential. |
| Credentials | Runner tokens reside in an owner-checked protected filesystem store. Local discovery resolves the documented runner file only at its verified local endpoint. Operators unlock separately. Atomic replacement, a directory lock, file type, link and permission checks protect the store. |
| Protocol | The Go adapter negotiates protocol 1, authenticates, correlates RPC replies and enforces request deadlines. Live monitoring consumes REST SSE or subscriptions on an advanced WebSocket endpoint. Gaps resume from the durable trace. Browser event streams carry sequence numbers and snapshot invalidations. |
| Editor | The adapter retains the complete editable server document and projects activity IDs and named exits onto Drawflow nodes and ports. Semantic edits modify the corresponding original fields. Canvas coordinates remain browser-local. Draft saves and publication supply both expected draft and published revisions. |
| Activities | The palette and generic configuration inputs come from the operator catalogue. Typed controls support module properties, bindings, route grants, provider/model selection, tools and structured callable contracts. Six templates produce ordinary editable drafts. |
| Execution | Session transcripts, Markdown, bounded text attachments, archive/restore, human requests, cancellation, visits, child runs, usage and journal inspection use public operations. The execution graph follows the pinned revision and incrementally reads authoritative trace pages. |
| Browser boundary | A one-time local launch link establishes an HttpOnly, SameSite=Strict session. Exact Host and Origin checks, CSRF tokens, no-store responses, no forwarded authorization redirects, locally bundled scripts, restrictive CSP and escaped rendering protect the browser boundary. Markdown raw HTML is disabled. |
| Distribution | Each target gets a standalone executable, installer and notices. The installer verifies release checksums, rejects links and unsafe archive paths, stages and checks the binary, atomically activates it, and retains the previous version. Server packaging remains headless. |

**Public API change.** The new optional `execution-topology` capability lets any protocol consumer request the graph of an execution it owns. Existing visit evidence alone could not identify unvisited branches, and operator draft access would have given the wrong authority and possibly the wrong revision. The query projects only the pinned activity IDs, titles, types, entry and named destinations. It adds no process, table, execution path or startup registration.

## User journeys and qualification

| Journey | Evidence |
|---|---|
| Independent installation | Native x64 archive installation, repeat installation, update check, verified activation, retained previous binary, rejected bad checksum and symbolic-link member, failed download and uninstall. Existing server files and client data survived. The executable also initialized its loopback listener in an empty Linux filesystem containing no language runtimes or server. |
| Connect and switch | Chromium connected through a TLS reverse proxy using an isolated trusted test certificate, saved a runner connection, explicitly unlocked operator access, discovered a second local server and switched back. A stale URL could not retrieve the first server's session through the second connection. |
| Deterministic authoring | Built a text-input → condition → human confirmation graph, connected named outcomes, saved, validated, published, ran, approved and inspected the result. Dragging a node preserved the draft revision. Concurrent browser tabs received a revision conflict and retained the unsaved edit. |
| Conversational agent | Selected a named Ollama connection and manually entered/discovered a model. A local HTTP fixture supplied model responses. A runner conversation resumed from the server transcript after the web process was stopped and restarted. |
| Callable and nested execution | Defined an object input with a named parameter using the contract form. Published the child, selected its exact revision in a parent block, followed the child execution, killed and restarted the server while the child awaited text, then answered and observed the result at the parent. |
| Independent module | The independent qualification host registered its manifest activity. The unchanged palette and inspector exposed it, edited its bounded integer and Boolean configuration, and saved the draft. |
| Compatibility | Tested the new server and the published v0.3.0 x64 AI archive. The older server supported authoring and execution with visits and journal inspection. The UI explained the missing topology capability. |
| Manual walkthrough | From a clean browser and private directories, discovered a local core-only host, unlocked local operator access, tested an unpublished approval draft, answered it, published, inspected history and restored the revision as draft revision 3. A 390-pixel-wide viewport had no document-level horizontal overflow. |
| Security and reliability | Go tests covered Host, Origin, CSRF, session access, unsafe credential files, TLS requirements, redirect refusal, reply correlation, incompatible negotiation, scope isolation, Markdown escaping, and replay after a gap. Go tests also passed with the race detector. |
| Existing framework | `scripts/qualify.sh` exited successfully, including 24 .NET unit tests, both build configurations, server integration and crash recovery, callable workflows, Elsa and agent framework qualification, module authoring, TUI and workflow editor tests, package checks, installation/update tests and native user-systemd readiness. |

The round-trip adapter test also covers parallel exits, backward edges, callable pins, bindings, route grants and unknown fields. The screenshots are captures of the actual browser test against a running server. [Editor](workflow-editor.png) · [Execution](execution.png)

## Footprint

Release-style builds used Go 1.27.5, `CGO_ENABLED=0`, `-trimpath` and stripped symbols. RSS is for the Go process. The browser, fixture provider, TLS gateway and execution server are separate processes.

| Measurement | Linux x64 result |
|---|---:|
| Executable | 11.41 MiB |
| Compressed release archive | 4.38 MiB |
| Embeddable browser JS and CSS, uncompressed | 810 KiB |
| Launch to first authenticated HTML, five fresh profiles | 11.6 ms median |
| Settled idle RSS at 60 seconds | 11.52 MiB |
| Idle process CPU during that 60-second window | 0 measured CPU ticks |
| RSS while authoring through TLS | 18.7 MiB |
| RSS while monitoring a suspended execution through TLS | 18.7 MiB |

The 60-second and startup measurements used `tests/measure.py`. Authoring and monitoring samples came from `tests/browser.py` and are point samples, not high-water marks. A separate headless AI-host spot check at 60 seconds measured 128.51 MiB RSS for the released v0.3.0 binary and 128.83 MiB for this build. Readiness took 0.890 and 0.892 seconds respectively. This single pair is insufficient to resolve a sub-MiB difference.

## Distribution status and remaining limits

- Native x64 execution passed. The ARM64 archive was cross-built on x64 (3.95 MiB compressed). The release workflow requires native ARM64 build, tests and installer execution. This workstation provides no native ARM64 evidence.
- Web assets first ship in v0.4.0. The release pipeline combines checksums and publishes independent assets after qualifying the merged commit on main.
- Protocol 1 supplies capabilities and workflow revisions. The displayed server identity is the local connection name. The server does not advertise an application build version in initialization.
- Native Elsa definitions without a server-supplied design projection can execute, but graphical editing and pinned topology require a projection. Node duration needs matching recorded start and completion evidence. Model capability accuracy depends on what the provider reports.
- Browser qualification used Chromium and a local inference fixture. Other browser engines, live inference vendors and native Raspberry Pi performance were not measured.
- Workflow definitions and operational records stay server-owned. The standalone module, embedded assets, installer and tests can move to a separate repository. Shared release coordination, product strings, module import paths and onboarding links are the remaining repository/branding integration points. Terminal source, distribution and qualification remain in place with feature development suspended.
