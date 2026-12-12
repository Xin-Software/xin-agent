> Follow-up: [Context refinement and completion delivery](context-refinement-review.md) supersedes the fixed-overhead interpretation below. The original measurements remain historical evidence for `777244f`.

# First-class Context and AI activities

Implementation based on `23308da`. Context uses the existing shared schemas, intrinsic operational values and native Elsa memory. No additional scheduler, value database or provider abstraction is introduced.

## Stage A: portable Context

The shared schema dialect adds `{"type":"context"}`. The value is an object with an ordered `messages` array. Each message contains `role` (`system`, `user`, `assistant`, `tool`) and an ordered `content` array. Content has an explicit `kind`:

- `text`: `text`.
- `call`: `callId`, `name`, structured object `arguments` (assistant only).
- `result`: `callId`, logical JSON `value` (tool only).
- `image`: base64 `data`, `mediaType` (`image/png`, `image/jpeg`, `image/webp`; user only).

Microsoft.Extensions.AI ChatMessage, TextContent, FunctionCallContent, FunctionResultContent and DataContent form the provider boundary. Public values do not serialize CLR type names. Function results retain logical JSON types. Context is effectively immutable JSON; mapping creates fresh Microsoft message objects. An image contains bytes, not a remotely fetched URL.

The initial bound is 64 KiB per Context, 128 messages, 32 content parts per message, and the existing 8,192-character content field bound. Ordinary value limits remain unchanged. Context-bearing structured results have a bounded 128 KiB envelope. The configured provider request budget can be smaller and remains authoritative; no pruning occurs to fit it.

A Context can contain outstanding calls as a returned value. A new model request requires their corresponding results. Duplicate call identities, orphan results, invalid roles/content, and unexpected fields are rejected. Calls stored in Context are history, not executable authority. Context-compatible assignment requires the explicit Context contract, not arbitrary Object or String coercion.

Initial supported providers use client-managed chat-completions messages. Arbitrary conversation IDs and author-supplied provider state are not accepted. Unsupported provider content must fail explicitly; no promise of lossless support for every provider's opaque reasoning/continuation protocol is made.

## Activity contracts

Managed Inference and Managed Agent take String. Custom Inference and Custom Agent take Context and return a structured result containing `context` and `response`, making the latest response directly accessible. Intelligent Dispatch takes String, requires exactly one assigned callable selection and exposes only projected callable outcomes plus the intrinsic operational continuation.

Context-management assignment selects a pinned ordinary callable and an explicit Context-producing terminal outcome. Other terminal outcomes are unsuccessful transformations, never silent fallback. The child runs before every substantive custom request. Custom activities never restore MAF sessions or call managed prompt construction.

## Construction and authoring

Create Context explicitly turns a String into one user message. Append Context accepts an existing Context and an explicit `messages` array, then validates the combined sequence. A tool-result fragment can therefore resolve pending calls without having to masquerade as a standalone valid conversation. Select Context retains explicitly ordered, unique message indices and rejects selections that break call/result integrity. Construct Object can target the Context contract; ordinary array/object bindings construct its messages. Explicit `require`, `safe`, `has` and fallback bindings can inspect array indices. An indexed read is not guaranteed merely because an array is declared: required access must be explicit. No implicit String conversion, summarisation, retrieval or compression is enabled.

The graphical type picker includes Context and exposes its structural fields. Custom activities expose a Context-management selector filtered to compatible published contracts and an explicit output selector. Managed instructions, history, skills and streaming controls are absent from Custom activities. Dispatch uses the existing stable assignment/outcome projection. REST and RPC schema documentation now describes Context, content variants, ContextResult and the assignment structure. Go consumers retain ordinary language-independent JSON values. Capabilities supplies the same server-owned `contextStructure` to session, interaction and tool-input forms; the client does not copy the contract. Browser qualification submits an explicit Context through the session form and verifies its returned logical value.

## Shared execution and governance

All activities use WorkflowModel/GuardedClient and the existing model profiles, provider connections, attempt reservations, settlement, evidence and resource checks. Managed Inference performs one request and never exposes tools. Its optional response schema remains strictly validated. Custom Inference exposes function requests in its structured response without executing them. Intelligent Dispatch requires exactly one valid assigned callable; unknown, absent, multiple and invalid selections fail before child admission. It has no response port and never makes a second request after child completion.

Custom Agent owns the mechanical loop. Native owner turns place the working Context in a `working.ACTIVITY` native operational variable. Detached model/tool operations return individual serialized completion receipts; only the owner publishes Context. Minimal activity control properties retain the current round, phase and newly actionable calls, not a second independent conversation. Native bookmarks suspend context management, callable invocation and human approvals. Only newly settled provider responses establish actionable calls; historical call content cannot dispatch a tool. Original provider call IDs are preserved in results.

A manager is a pinned ordinary child invocation before every model request, including the first. Its selected Context-producing outcome replaces the working value. Failure or cancellation propagates; an unselected application outcome fails transformation. Uncertainty and native faults remain distinct. There is no fallback to the old Context. Invocation depth, grants and accounting include the manager and any models it deliberately invokes.

Trusted callable arguments are resolved through existing binding infrastructure and frozen for the occurrence. Provider attempts to supply those fields are rejected. Repeated direct tool approvals now have stable operation identities distinct from the owning occurrence; approving one call cannot approve another. No approval decision or Context content confers resource authority.

## Managed Agent and Harness

The isolated [HarnessReview probe](../tests/qualification/HarnessReview/README.md) tests the installed-compatible Microsoft.Agents.AI.Harness 1.29.0 API, session serialization and mixed local/external function calls with built-in resource capabilities disabled. Harness returned both calls unhandled, whereas the qualified ChatClientAgent handoff exposes the external callable at the durable boundary. Changing the bypass setting did not resolve this difference.

Managed Agent therefore retains ChatClientAgent with the existing governed tools, callable bookmarks and session serialization. This is the explicitly permitted fallback, not a claim that Harness cannot ever support these requirements. Adopting Harness needs a separately qualified mixed-call handoff. No production package update, filesystem memory, web search, delegation or independent approvals were enabled. Sources: [Harness package](https://www.nuget.org/packages/Microsoft.Agents.AI.Harness/1.29.0) and [Microsoft Harness documentation](https://learn.microsoft.com/en-us/agent-framework/concepts/harness); the executable package probe is the behavioural evidence.

## Persistence, evidence and development state

Native scoped operational variables remain authoritative. Context replacement does not consult session transcripts or evidence. Managed Agent alone can restore its configured MAF session. Custom activities reject managed history, injected instructions/skills, provider-managed conversation identifiers and unsupported continuation state. Supported portable content is mapped into fresh MEAI objects for each request. Unsupported content/metadata fails rather than being silently flattened. Provider-internal instructions are outside Xin's visibility; the captured HTTP fixture verifies Xin's submitted request.

Existing model invocation records remain the accounting authority. Optional prompt evidence records roles, text, structured calls/results and tool declarations; image payloads are currently described as omitted rather than duplicated into prompts. Evidence disabled does not affect execution. Context-management children are ordinary inspectable invocations. Removing working messages does not delete optional historical evidence, and retained evidence never feeds Custom Context.

Development schema is now **7**, separating approval interaction identity from occurrence identity. Old state is rejected. Preserve an old state directory for diagnosis and select a new empty directory; no automatic deletion or migration is supplied. Recreate/re-publish definitions using the five activity kinds. Old Agent/Inference aliases are removed. Built-in and editable example workflows use the new kinds.

## Qualification and measurements

See the final qualification ledger below. Tests use actual service publication, native persistence and provider HTTP transport, not only pre-conversion Context inspection.

`tests/workflow_context.py` verifies basic native composition; invalid Dispatch selections; Custom Inference call requests without tool execution; unsuccessful manager outcomes preventing dispatch; and authoritative replacement across three Custom Agent requests, two callable human suspensions and SIGKILL/restart. The distinctive removed message stays absent from later HTTP requests and final Context. Evidence is disabled in this decisive scenario. A separate hard-termination test interrupts a Custom Agent provider request, verifies uncertainty after restart and confirms exactly one HTTP request without redispatch. Registered-tool qualification includes repeated direct Custom Agent approvals, restart before the second approval, three model requests and exactly two substantive tools.

[Raw Release measurements](measurements/context-ai/) and [ContextPerformance](../tests/qualification/ContextPerformance/Program.cs) measure mapping, serialization and replacement. Five samples of 200 operations follow warm-up, tiered compilation disabled. The final measurement pass ran on an otherwise idle local Intel i5-8400 (six cores), Linux x64, .NET 11.0.1/SDK 11.0.101; hosted CI ran on separate hardware. For 1/16/64 messages (about 0.6/9.1/36.4 KiB), median provider mapping was 11.6/151.3/593.4 microseconds and 8.3/98.3/386.7 KiB allocated per operation. JSON serialization was 0.8/8.6/35.7 microseconds. Restore plus validation was 12.2/155.7/614.6 microseconds. Replacing 64 messages with 32 was 334.1 microseconds. These characterize the new portable conversion boundary; they do not measure native SQLite persistence or establish improvement over the previous architecture.

The workflow benchmark uses the Release fixture provider, identical runtime settings, evidence disabled and ordinary managed single-request execution as the comparison. Raw samples include cold execution, polling wall time, process RSS, native state size, database allocated pages and WAL file length. These are not physical write volume. Warm-run median wall times were 25.5 ms for Managed Inference, 515.7/516.0/517.4 ms for Custom Inference with 1/4/16 messages, and 515.7 ms for one-request Custom Agent. The Custom path includes a native background dispatch/completion boundary even for an immediate fixture response; its fixed overhead dominates this workload. The follow-up refinement established that the default native queue throttle dominated this delay; most of it can be removed without changing durability or cancellation semantics. These baseline measurements alone did not establish that cause. Native terminal state sizes were 1.7 KiB (managed) and 2.3/4.0/10.8 KiB (custom). Fixture token counts are fixed accounting observations, not token-efficiency measurements. Context effectiveness, real provider latency and task quality are not claimed.

## Explicit limitations

- Portable content initially supports text, structured calls/results and bounded inline images. Audio/video, opaque reasoning/continuation protocols and provider-managed histories are not qualified for Custom activities and are rejected where represented by unsupported content/state.
- Context is capped at 64 KiB; each text/base64 field retains the existing 8192-character bound. This intentionally limits inline images. The convenient `response.text` field is also an ordinary bounded String (8192 characters); a longer aggregated textual response fails contract validation rather than being silently truncated. Structured response messages remain explicitly represented. Larger media needs a separately governed reference contract rather than unrestricted payloads.
- Harness adoption remains deferred for the demonstrated durable handoff difference. Managed Agent uses the qualified MAF implementation.
- No automatic Context policy, memory retrieval, completion evaluator or introspection catalogue is included.
- Native ARM64 server execution requires suitable hardware; cross-publishing and Go ARM64 checks do not establish it.

## Final qualification ledger

Production candidate **`ef9e7d18cc34321e334f550850c1b44df308176b`** passed [hosted qualification 48904144333](https://github.com/Xin-Software/xin-agent/actions/runs/48904144333) on 12 December 2026. All required jobs succeeded: complete server qualification driver, x64 Go/web, ARM64 Go/web, and packaged Chromium journeys. Release publication was intentionally skipped on `dev`.

Executed qualification includes:

- 198 .NET tests; Debug/Release builds; locked restore; formatting verification; native Elsa and MAF fixtures.
- Actual-provider Context replacement across callable human suspension and SIGKILL/restart, with evidence disabled; no hidden history or discarded-message reintroduction.
- Invalid Dispatch selections without child admission; Custom Inference function requests without automatic execution; manager failure/unselected outcome preventing model dispatch.
- Hard termination during a Custom Agent provider request: uncertainty retained, no redispatch.
- Native Create/Append/Select Context composition, including explicit tool-result fragments resolving pending calls without executing historical content.
- Repeated direct Custom Agent tool approvals with restart, distinct approval identities, three model requests and exactly two substantive tool operations.
- Existing native memory integrity, operational propagation/recovery, strict Join, Race, cancellation, session mutations, accounting, resource authority, record invalidation and recovery suites.
- Browser Context contract/assignment authoring and direct Context session submission; functional execution, independent registered-tool and module journeys; REST/RPC consumers; Go tests and six JavaScript tests.
- Linux x64/ARM64 package builds, installer preservation/failure checks and native x64 user-systemd sandbox checks.

All local driver stages also passed, resuming after correcting formatting. An additional local scenario cancelled Custom Agent during a Context-management human suspension: zero model requests, parent cancelled, and stale interaction response rejected. Initial candidate `7d74690` passed [48901801410](https://github.com/Xin-Software/xin-agent/actions/runs/48901801410); intermediate run 48903176722 was cancelled because the session-form correction superseded it.

ARM64 Go/web execution was native on the hosted ARM runner. ARM64 server binaries were cross-published; **native ARM64 server execution was not performed**. Controlled HTTP fixtures establish request construction and recovery behaviour, not live-provider effectiveness or universal provider-specific protocol support. The subsequent qualification-report commit changes documentation only.
