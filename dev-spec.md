# Xin Agent — Development Specification

**Historical proposal.** See [current architecture](docs/architecture.md) and [qualification](docs/acceptance.md).

**Original status:** Proposed for implementation · **Specification revision:** 3 · **Release target:** 0.1.0 · **Date:** 2026-12-09

## 1. Objective and design principles

Build `xin-agent`, a lightweight, headless, self-hosted .NET workflow execution framework with first-class agentic activities. The product is independent of any organisation, external product, provider, messaging platform or task-management system. Its distinguishing property is that execution behaviour is a user-composed, versioned workflow rather than a fixed harness loop.

Use Elsa Workflows 3 for durable orchestration and Microsoft Agent Framework (MAF) for the optional high-level Agent activity; use Microsoft.Extensions.AI for optional single-call Inference activities. Do not build competing workflow or automatic tool-calling engines. **The host owns operational guarantees; the user owns the execution graph.** A workflow may have zero, one or many inference or agent activities. There is no mandatory identity, model, provider, session, reasoning loop, context preparation step or memory strategy. The host must start and execute a deterministic workflow without AI modules or inference credentials.

Six concepts are first class: host, resources, activities, workflows, observability and interaction. Resources are independently registered, dynamically discoverable and composable workflow data. Activities consume and produce typed values and resource references. Workflow authors can select resources, route between models, chain and parallelize inference, build explicit tool loops, suspend on external events, inspect execution evidence and incorporate human gates. These strategies are not special cases in the host. Operational limits, security and evidence recording cannot be bypassed by graph composition.

First iteration: demonstrate actual graph interchangeability, dynamic resource selection, deterministic and agentic workflows, bounded inference, durable execution and delegation, queryable evidence and interactive JSON-RPC over WebSocket. Supply a minimal client, not a GUI.

## 2. Scope and non-goals

### Required for 0.1

- C# 15 / .NET 11, ASP.NET Core, embedded Elsa 3, SQLite, structured logging and OpenTelemetry. Optional registered modules for MAF, Microsoft.Extensions.AI and an OpenAI provider; fake provider for tests. Core must build and run without AI modules.
- Multiple named resources, profiles, workflows and independently correlated runs in one host. No singleton agent configuration; default one active execution/inference slot, configurable bounded concurrency. Suspended workflows release active slots.
- Typed, versioned resources and explicit dynamic discovery, filtering, selection, combination and transient configuration; resource access enforcement and protected credentials. Read-only skills by default, explicit administrative registration only in this release.
- Declarative Elsa definitions and reusable subworkflows; version pinning and import/select without recompiling. Include deterministic, standard, routed, explicit loop, multi-inference, dynamic-resource and interactive delegation examples.
- Optional high-level Agent and low-level Inference activities, shared tool execution, context/session activities, generic HTTP tools, external delegation and durable events.
- Durable HTTP admission, status, cancellation, event inbox, workflow suspension/resumption, run/session persistence and recovery.
- First-class execution journal and usage ledger, OpenTelemetry export, bounded queries and workflow introspection activities.
- Authenticated JSON-RPC 2.0 over WebSocket, live structured events, reconnect/replay, durable human interaction broker, explicit user-gate activities, bounded live agent/tool interaction and a test client. REST and WebSocket share application services and authority.
- Linux ARM64 and x64 release artifacts, systemd example, real Elsa/fake-provider integration tests, resource measurements.

### Non-goals

No graphical interface or Elsa Studio deployment, distributed scheduler, multi-tenant SaaS, product-specific integrations, infrastructure provisioning, arbitrary dynamic DLL/remote code loading, untrusted arbitrary workflow scripts, built-in autonomous skill rewriting, automatic recursive delegation, vector database, provider-specific account automation or production rollout. No custom automatic agent loop for conventional MAF execution. Do not make a paid subscription usable by assuming it exposes an API; use only documented, authorised provider authentication. No guarantee of exactly-once external effects, arbitrary .NET stack persistence or unrestricted steering of an in-flight provider request.

## 3. Architecture and dependency boundaries

```text
REST clients / JSON-RPC WebSocket clients / authenticated event sources
                              |
          Host: admission, authorization, execution supervisor
          Interaction broker / event stream / journal query services
                              |
           Elsa runtime: definitions, activities, bookmarks
                              |
       Typed resource catalogue <--> workflow-scoped values
                              |
       Registered activity modules (independently optional)
        |                 |                |              |
   Inference           Agent           Tools/HTTP    Context/Skills
   IChatClient         MAF             Processes     Events/Interaction
        |                 |                |              |
      Shared policy, budget, journal and resource resolution services
                              |
              SQLite / protected artifacts / OpenTelemetry
```

Suggested logical projects: `Xin.Agent.Core` (contracts and policy), `Xin.Agent.Hosting`, `Xin.Agent.Workflows` (Elsa adapters), `Xin.Agent.Resources`, `Xin.Agent.Persistence`, `Xin.Agent.Observability`, `Xin.Agent.Interaction`, and optional modules `Xin.Agent.Inference`, `Xin.Agent.Agents`, `Xin.Agent.Skills`, `Xin.Agent.Context`, `Xin.Agent.Tools`, `Xin.Agent.Http`. Avoid gratuitous project count; enforce dependency direction by project references and tests. Core contracts must not reference MAF, OpenAI or provider-specific types. Explicit trusted startup module registration; no arbitrary runtime code installation. A module registers resource types, validators, services and activities. A single host executable may bundle modules while a core-only composition remains buildable/testable.

Elsa owns workflow execution, not security; MAF owns the high-level agent loop, not the workflow lifecycle. Reuse application services across REST, JSON-RPC, activities and AI-function adapters. Resource resolution and access checks occur at point of use, not just admission. Workflows can narrow authority but cannot expand it, reset budgets or suppress audit records. Elsa bookmarks and MAF serialization are not atomic external-effect journals.

## 4. Framework qualification (first milestone)

Before expanding the solution, pin exact compatible NuGet versions with lock files and document a small executable spike. Verify:

1. A real MAF `ChatClientAgent` can use an `IChatClient`, call an approved function, serialize/restore an `AgentSession` and intercept **each underlying provider call**, including automatic function-loop calls and SDK retry paths. Avoid accidentally registering two function-invocation layers. Verify the selected OpenAI adapter, usage fields, reasoning/output limits and cancellation. Use non-streaming first if streaming complicates correct accounting.
2. Embedded Elsa can import/publish a declarative workflow, run it, persist a bookmark in SQLite, restart, and resume it from a stimulus. A second definition runs on the same host binary. Establish supported activity registration, JSON format, instance identifiers and fault/cancellation semantics. Pin actual framework APIs; pseudocode in this document is conceptual, not a requirement to invent matching method names.
3. Confirm both frameworks and SQLite dependencies build and publish for `linux-arm64` and `linux-x64`. Prefer stable packages; if a preview is necessary, document the exact risk and isolate it behind an adapter. Do not silently swap the mandated frameworks if the spike fails; record the blocker and alternatives.
4. Prove that the raw low-level client exposes model tool requests without automatically executing them. Establish safe, typed conversion of assistant/tool messages and session/history state between activities. Do not mix a provider-specific opaque session with another provider/model unless explicitly supported.

5. Verify Elsa typed input/output and persisted variables for resource references, dynamic selection, subworkflow invocation and parallel branches. Demonstrate core-only startup without any provider registration. Test actual behavior of parallel activities rather than assuming simultaneous execution.
6. Verify ASP.NET Core WebSocket JSON-RPC transport, ordered journal replay/live handoff and persisted interaction bookmark. Qualify MAF tool approval and streaming behavior: determine whether an agent can safely stop at a checkpoint and reconstruct a fresh continuation with tool-call/result pairing. If not, support bounded in-memory live interaction with explicit interruption on restart; durable explicit gates remain mandatory. Verify cancellation and incomplete stream accounting.
7. Verify .NET ActivitySource/Meter instrumentation around all provider/tool calls, correlation across restored workflow instances, and a local journal query during active execution. No collector required.

Commit spike evidence and decisions before completing the main feature slices.

## 5. Resource model, configuration and extensibility

### 5.1 Resource catalogue

A resource is a typed, identifiable capability, configuration or state reference. It does not execute by itself. Use stable IDs, resource type, schema version, revision/digest, metadata, access scope and lifetime. Persist JSON-compatible references, not live clients, functions, credentials or handles. Define provider-neutral DTOs in core; module-specific schemas remain with modules. Initial resource types:

| Type | Meaning |
|---|---|
| Provider connection | Authorized endpoint/adapter and protected credential reference |
| Model | Provider reference, model identifier, capabilities and defaults |
| Inference entitlement | Optional authorized billing/subscription or quota reference; distinct from event subscription; no implied API access |
| Skill | Metadata, immutable content revision and approved artifacts |
| Tool / toolset | Typed callable contract and named collection of allowed tool references |
| Prompt / instructions | Versioned reusable content |
| Agent profile | Optional bundle of model, instructions, skills, tools, session/context and policy references; not an execution lifecycle |
| Session / context store | Optional durable history or memory resource; explicit read/write scope |
| Endpoint | Configured external service and allowed operations |
| Event subscription | Source/filter/correlation binding and authorized trigger/wait scope |
| Execution policy | Limits and access restrictions (can only narrow host authority) |
| Evidence reference | Authorized run/journal/trace query target, not an unrestricted transcript |

Use resource lifetimes: persistent operator-managed catalogue; workflow-scoped transient selection/configuration (persist across bookmarks); activity-scoped overrides (not globally visible). Keep immutable revisions pinned when a reference is resolved for execution; record actual resolved versions. Explicitly define when a workflow may request latest revision; resumed work must not silently acquire changed privileges. Current revocations always prevail. Transient resource construction cannot mint credentials, broaden endpoints, register executable code or change persistent policy. Persistent changes require administrative authority; no skill auto-rewrite in v0.1. A future workflow may propose a revision through an approval-controlled publishing module.

### 5.2 Dynamic resource composition

Expose typed catalogue discovery and safe resolution to workflows. List metadata without secrets or unrestricted full content; filter by type/tags/capabilities, scope and allowed IDs. Use Elsa expressions, collections and variables for selection/combination rather than building a competing expression language. Provide explicit activities for listing, resolving, loading bounded content and composing transient resource bundles. Inference-based selectors return constrained structured IDs, not executable definitions or credential references. Validate selections against the candidate set and current authority; missing/revoked selections fail closed or take an explicit safe fallback. Deduplicate references, preserve deterministic ordering and cap list/content sizes. A workflow can select skills before an Agent invocation, select different toolsets on different branches, or pass the output of one Inference activity as the context of another. Neither the catalogue nor the Agent activity autonomously imposes a selection algorithm.

Optional profile precedence: explicitly supplied permitted activity values override profile defaults, which override model defaults; intersect all authority/policy scopes rather than unioning privileges. Validate incompatible model capability, tools, response schema and session/provider pairing. Record both requested and effective settings. Independent activities use fresh sessions by default; sharing must be explicit.

### 5.3 Configuration example

Strongly typed validated .NET configuration, schema/version and documented file/environment/secret-reference precedence. Illustrative shape (implement and document actual schema):

```json
{
  "modules": ["inference", "agents", "skills", "tools", "http"],
  "resources": {
    "providers": {"primary": {"type": "openai", "credentialRef": "provider-secret"}},
    "models": {
      "efficient": {"provider": "primary", "model": "<configured-id>"},
      "review": {"provider": "primary", "model": "<configured-id>"}
    },
    "skillRoots": ["/etc/xin-agent/skills"],
    "toolsets": {"read-only": ["files.read", "skills.read"]},
    "profiles": {"reviewer": {"model": "review", "toolset": "read-only"}}
  },
  "limits": {
    "maxModelCalls": 25, "maxContextTokens": 32000,
    "maxTotalInputTokens": 250000, "maxTotalOutputTokens": 20000,
    "maxActiveInferenceSeconds": 300, "maxRepeatedToolFailures": 2,
    "maxToolCalls": 50, "maxConcurrentInferenceRuns": 1,
    "maxToolOutputBytes": 32768, "maxWorkflowAgeHours": 24
  }
}
```

These are proposed starting limits, not measured guarantees. A deterministic-only configuration omits AI modules, providers and models entirely. Do not require global model, profile or agent identity. Validate missing resource types, references and capabilities when publishing a definition and again for dynamic values at use. Credentials resolved only by trusted services, never included in catalogue metadata, workflow state, prompts, schemas, API output or logs. Record config/definition/policy revision and effective resource revisions per execution. Retain compatible pinned definitions/resources until dependent runs finish; migration explicit.

### 5.4 Skills

Support `SKILL.md` with YAML front matter (`name`, `description`), bounded metadata and on-demand content loading. Reject duplicates, traversal, unsafe symlinks and oversized files. Optional assets follow safe-root policy. Skills are data, never permission grants or commands executed on load. Workflows may select and load skills explicitly or make approved metadata available to an Agent for progressive loading. Protect skills/instructions outside writable workspaces with OS permissions; demonstrate under service identity. No automatic discovery from arbitrary paths or autonomous editing.

## 6. Workflows and activity catalogue

Use Elsa native declarative definitions, not a custom graph language. Allow only registered trusted activity types and approved expression capabilities; disable untrusted arbitrary scripts. Operator import/publish is administrative, not an ordinary AI tool. Validate typed inputs/outputs, limits and dependencies; pin definition and subworkflow versions at admission. Keep persisted variables JSON-compatible and bounded. Elsa supplies routing, loops, switches, fan-out/fan-in, timers and composition; use native facilities where qualified. Limit deterministic loops, activity count, nesting, age, concurrency and resume frequency. A workflow can execute with no agent, model or session. Default one active slot, release on durable wait; serialize mutation of shared session state.

Names below are logical contracts, not prescribed framework APIs. Implement a minimal usable set; reuse native Elsa equivalents where they satisfy the same contract.

| Activity | Contract |
|---|---|
| `ListResources` | List authorized bounded metadata by type/filter |
| `ResolveResource` | Resolve typed reference and revision under current authority |
| `LoadResourceContent` | Retrieve bounded skill, prompt or other approved content |
| `ComposeResources` | Construct workflow-scoped resource bundle; no persistent mutation |
| `Inference` | Single model invocation with explicit resource/model/context/tools/schema; returns response, proposed tool calls, usage, finish reason; no implicit tools |
| `Agent` | Complete bounded MAF run with optional profile or dynamic resources, optional session, allowed tools; returns outcome, usage and optional session checkpoint |
| `LoadContext`, `SaveContext` | Explicit bounded history/session operations; no implicit replay across activities |
| `CompactContext` | Optional explicit bounded compaction; any model call uses budget pipeline |
| `ExecuteTool` | Validate and invoke one authorized typed tool; bounded result |
| `HttpRequest`, `ExternalOperation` | Named configured operation through shared HTTP executor |
| `EmitEvent`, `WaitForEvent` | Durable outbox/inbox and correlated bookmark |
| `WaitForExternalResult` | Durable wait with deterministic bounded status reconciliation |
| `GetExecutionTrace`, `GetUsage`, `GetRemainingBudget` | Authorized bounded current/historical execution evidence |
| `QueryExecutions`, `GetToolHistory`, `GetExecutionMetrics` | Filtered paginated evidence and statistics |
| `AnnotateTrace`, `RecordMetric` | Append attributed custom annotation/metric, not alter audit records |
| `RequestInput`, `RequestConfirmation`, `RequestChoice` | Persist interaction and suspend until authorized response/expiry/cancel |
| `Notify`, `GetInteractionHistory` | Nonblocking information and scoped historical decisions |
| `EmitOutcome` | Record typed final result and outcome |

Inference inputs: provider/model reference, messages/instructions, optional skill content, tool definitions, reasoning settings, schema and output bound; output typed message, proposed calls with IDs, usage and termination reason. Agent accepts explicit resolved resource references or optional reusable profile, per-activity overrides, optional session and context. MAF automatic invocation stays within Agent; Inference does not execute tools. No special routing/consensus/self-improvement policy in either activity. Both share provider budget, policy, evidence and interaction services. Use a fresh independent context for review unless author explicitly shares one.

### Required example definitions

- `deterministic@1`: typed input -> transform -> emit outcome/event, no AI modules or credentials.
- `standard@1`: resolve selected profile/resources -> Agent -> optional save session -> outcome.
- `routed@1`: Inference classifies using constrained enum -> Elsa branch selects different model references -> Agent -> outcome. Invalid classification follows documented bounded fallback.
- `composed@1`: discover skill/tool/model metadata -> Inference selects allowed IDs -> validate and compose transient bundle -> Agent with selected resources -> fresh independent review Inference. Record effective resources. Catalogue unchanged.
- `multi-inference@1`: sequential chain and fan-out/fan-in example with distinct model/context settings, results consolidated by another Inference; all share cumulative run budget. Bound concurrency; document Elsa scheduling semantics.
- `explicit-loop@1`: Inference -> validate proposed calls -> ExecuteTool -> append paired tool results -> loop or terminate under limits. No implicit function execution.
- `evidence-driven@1`: retrieve usage/tool evidence -> branch on metrics -> optionally retry with different allowed resources if budget remains -> record outcome. Historical evidence can inform a separate evaluation workflow without automatically injecting full traces.
- `interactive@1`: Agent or deterministic proposal -> durable confirmation/choice -> branch approve/revise/reject; demonstrate free-text request and policy-required gate that cannot be bypassed by graph omission.
- `delegated@1`: submit generic external task -> persist correlation -> suspend -> authenticated event or bounded reconciliation -> authoritative result -> optional assessment -> outcome. Human-only external checkpoint is preserved, not auto-granted. Other runs execute while waiting.

Import/select definitions on unchanged binary. New runs use chosen versions; existing runs stay pinned. No hot reload required if documented. Include reusable versioned subworkflow with typed inputs/outputs. Examples may share definitions to limit code; each required behavior must be tested independently.

## 7. Inference and context budgets

Inference is optional. For any run that invokes it, a primary acceptance driver is preventing uncontrolled cumulative consumption across all activities, subworkflows and parallel branches. Enforce limits in application code, not prompts. Account for every billable provider call (routing, summarisation, review, tool loop, error retries) in a run-level persistent ledger. Put the budget guard at the actual provider-call boundary, below automatic function invocation. Disable implicit SDK retries or instrument and reserve each attempt. Prevent parallel calls from independently spending the same remaining budget. Default concurrency one.

Before a call, calculate a conservative token estimate for complete outgoing messages, tool schemas, instructions and provider overhead. Reject oversized context; any compaction must be an explicitly composed activity or an explicitly configured bounded Agent behavior, within budget. Reserve estimated input and an enforced maximum output allocation; include reasoning tokens where provider semantics require it. Reconcile against actual usage, including cached input separately where reported. Count cumulative input even if cached. If actual usage is absent, retain conservative reservations or stop; do not count unknown usage as zero. Provider token estimation is not an exact hard monetary cap: record uncertainty and possible single-call overshoot; never continue after overshoot. Persist call intent before submission; charge/hold ambiguous attempts conservatively on restart. Where a provider enforces output caps, set them explicitly. If no reliable bound exists for a selected provider/model, reject it under strict policy. Dollar estimates optional; label estimates and record pricing configuration/version. Provider billing is authoritative.

Define run-level limits for model calls, context, cumulative input/output, total tool calls, repeated identical/no-progress tool failures, active inference wall time, total workflow age, result bytes, process/HTTP timeouts, activity/resume count and global concurrency. Suspended duration does not consume active inference allowance, but does count toward workflow age. Budget ledger survives suspension and restart. No implicit fallback to another credential/provider or unlimited retries; explicit workflow routing may select another authorized resource within the same remaining budget. Stop with explicit `budget_exhausted`, `timeout`, `tool_failure_limit`, or `usage_uncertain` reason; do not claim success from a partial summary. If summarisation is attempted at a limit, it must fit reserved budget; deterministic fallback is acceptable.

Context is explicitly composed workflow data: trusted instructions + selected request/history/skills and bounded tool output. No mandatory global context or session. Persist raw journal separately from model context, not repeatedly injected. Use bounded history/recent window and optional budgeted summary, preserving necessary tool-call/result pairing and authoritative instructions. Summaries are untrusted context, not policy. A fresh request need not replay all previous sessions. Session key explicit, default isolated new session for independent request; durable session continuation opt-in. Never silently merge unrelated conversations. Store framework session serialization with framework/provider version; reject incompatible restored state or start an explicitly recorded fresh session rather than guess.

## 8. Tools, process execution and HTTP

Tool registry uses typed arguments/JSON schemas, explicit names, descriptions, required capability, timeout, output limits and side-effect classification. Register as MAF functions and Elsa adapters over one execution service. Validate model-proposed arguments independently. Tool responses include outcome, bounded output and truncation indicators. Never blindly retry writes. Record durable intent before a side effect and result after; mark ambiguous side effects uncertain, do not replay automatically. Read-only operations may use bounded retry. Repeated-failure fingerprint uses normalized tool/arguments and error category without logging secrets.

Minimum local tools: skill list/read, file read/list, restricted write/edit within approved workspaces, bounded command execution. Prefer executable + argument array, explicit cwd and minimal env; allowlist executables/operations as appropriate. No implicit shell expansion. Optional unrestricted shell is a separate high-risk operator capability, disabled by default; it must not be described as sandboxed merely because cwd is restricted. Validate canonical paths including symlinks and traversal; use OS-level isolation/permissions for hard boundaries, protect credentials and governing files. Do not expose host env wholesale to child processes; configure necessary secrets/credentials explicitly and avoid returning secret-bearing stdout. Run non-root. Child timeout/cancellation terminates its process group or equivalent managed scope and collects bounded output. Document limitations on descendant process recovery, process identity/PID reuse and service stop. First release supports bounded synchronous local commands; long-lived external work should use configured asynchronous services, not an uncontrolled local child. If background local process tooling is added, persist handle identity, completion and reconciliation rather than pretending reattachment is automatic.

HTTP tools: configure origin, named operation, method, path template, input/output schema, auth secret reference, timeout, max body, allowed status, side-effect semantics and retry policy. Use typed parameters and escaped path segments, no arbitrary URL, host, redirect or auth chosen by the model. Enforce TLS validation, allowed origins and deployment network policy; prevent SSRF and redirect credential leaks. Permit explicit loopback HTTP only for approved development. Do not expose arbitrary OpenAPI operations automatically, especially admin/security operations. Initial module may use a small curated subset of OpenAPI; full dynamic discovery and schema refresh is future work. Record contract revision. No raw external responses or secrets in routine context; project bounded results.

## 9. REST API and run contract

Native versioned HTTP API with OpenAPI. Loopback by default, protected TLS ingress for remote access. Bearer or explicitly configured authenticated principal; separate operator, workflow runner, observer and interaction responder permissions; scope by resource/run/action. Bound payloads and query pages. No raw Elsa admin API by default. REST and WebSocket commands share application services, authorization, idempotency and state transitions.

| Operation | Required behavior |
|---|---|
| `GET /v1/capabilities` | Protocol/schema versions and supported features, advertise only verified capabilities |
| `GET /v1/resources` | Authorized metadata catalogue, filtered/paginated; no credentials |
| `GET /v1/workflows` | Accessible definitions and versions |
| `POST /v1/runs` | Required workflow reference/version (or explicit operator default workflow), typed input object, optional correlation/session reference, Idempotency-Key; 202 after durable admission with run ID/state |
| `GET /v1/runs` and `GET /v1/runs/{id}` | Scoped listing and authoritative run state, workflow version, result, usage, failure/uncertainty and continuation references |
| `POST /v1/runs/{id}/cancel` | Idempotent cancellation request; report observed state, not guaranteed external termination |
| `GET /v1/runs/{id}/events` | Bounded event replay by sequence with explicit retention gaps |
| `GET /v1/runs/{id}/trace` | Bounded authorized evidence projection |
| `GET /v1/interactions` / `GET /v1/interactions/{id}` | Discover pending/current requests with scope checks |
| `POST /v1/interactions/{id}/respond` | Authorized validated response, idempotency key and expected revision |
| `POST /v1/events` | Authenticated durable external event submission |
| `GET /health/live`, `GET /health/ready` | Minimal non-sensitive probes |

No required `model` argument on run submission. Model references belong to activity inputs and workflow variables, not the host run schema. Native states: queued, running, suspended, completed, failed, cancelled, interrupted, uncertain. Suspended reason distinguishes event, input, approval, timer. Unknown is not success. Reject invalid input before side effects, 400/422; auth 401/403; pre-admission capacity 429; idempotency mismatch or competing response 409. Version and document stable error schemas. Use unguessable IDs and enforce ownership independently of them.

Support full-lifecycle runs that remain suspended until outcome. Optional explicit durable continuation handoff: commit child identity/start intent before parent reports accepted/delegated (not child completion); correlate budgets and ownership, recover once. If not implemented, document full-lifecycle-only support. No silent detach. Provide operator-only inspection and reconciliation; no destructive reset as recovery shortcut.

## 10. Generic asynchronous external-service integration

Provide reusable HTTP tools and activities for communicating with operator-configured REST services. Do not add a dedicated client for any particular external product. Demonstrate the integration against a small test service with a published OpenAPI contract. Its illustrative operations are create task, inspect status, retrieve result, inspect/respond to input or approval requests, and request cancellation. Endpoints, field mappings, expected states, authentication, operation permissions and idempotency semantics are configured per integration rather than fixed by the core runtime. A bounded curated operation catalogue is sufficient; automatic discovery of arbitrary OpenAPI tools is not required.

Persist stable operation keys and intended payloads before mutating requests. Reuse keys only for identical operations and within a service's proven idempotency retention. Store returned external resource IDs and correlate them with local runs. An acceptance response is not proof of remote start or completion. On timeout or lost response reconcile using the documented service contract; if safe reconciliation is impossible, retain an uncertain outcome for operator review rather than resubmit. Respect external capacity and retention. Treat incomplete history and truncated results explicitly. Bounded deterministic polling with backoff and jitter is a fallback, not a reason to invoke inference on every poll.

### Authenticated events and bookmarks

Implement a generic durable event envelope containing schema version, event ID, source identity, event type, correlation ID, timestamp and bounded JSON payload. Support authenticated API ingress and an optional configured HMAC-SHA256 webhook receiver. Define and publish the exact signature contract for the sample receiver (timestamp, event ID and raw body bytes), verify in constant time, check freshness and header/body agreement, and scope credentials to configured sources. Support secret rotation overlap where configured. Never use an event-supplied URL as an outbound target. Fetch authoritative external status from the configured origin before making consequential transitions.

Persist receipt and work atomically before 2xx. Deduplicate by source/event ID; retain compact receipts for the supported replay horizon and document expiry semantics. Events may arrive before the admission response or bookmark is stored; retain and correlate safely when the wait is registered. Handle duplicate, out-of-order and early events, stale state, crash between receipt and stimulus, concurrent polling/callback, and terminal completion while waiting for input. Persist resume intent and make resume handling idempotent. No inference in the HTTP receiver. Unknown or malformed events fail closed or are quarantined with evidence. Connection events trigger reconciliation, not automatic resubmission.

For approval or input requests, retrieve current authoritative checkpoint details. Human-only approval must use independently verified human authority; the harness cannot substitute an agent credential. Default deny grants; only explicitly permitted responses may be sent by a workflow. A successful response write does not establish execution or checkpoint closure. Keep administrative recovery actions out of ordinary agent tools. External services own their execution environments and security controls; the harness must not provision infrastructure or bypass them.

## 11. Persistence, lifecycle and recovery

Single host writer on a local filesystem with SQLite locking. Use Elsa EF Core SQLite stores for workflow instances/bookmarks/definitions; use app-owned tables for runs, admission keys, sessions, policy revisions, usage ledger, tool/external operation intents, event inbox/receipts, continuation/outbox and audit records. Separate DB files are acceptable (recommended if framework migrations require it); document cross-store crash consistency and reconcile via durable intent/outbox, not assumed distributed transaction. WAL where supported, bounded busy timeout, transactional writes, single-writer process guard. Schema migrations versioned, backup/restore documented; never apply untested migrations to live state.

Admission atomically records identity + request fingerprint + key + run + start intent before response. Background supervisor starts/resumes Elsa with stable association; handle crash between admission and workflow creation and between creation and link persistence. Use deterministic IDs or verified lookup; if uniqueness cannot be proven quarantine rather than create duplicate. Duplicate identical submissions return original run; different payload conflicts. Scope keys by stable principal and endpoint/operation; document retention and never expire unresolved keys. Default retain compact admissions indefinitely or clearly expose expiry; no automatic re-admission on expired identity. API readiness only after migrations and reconciliation infrastructure ready.

Native states: queued, running, suspended (waiting event/approval), completed, failed, cancelled, interrupted, uncertain. Persist allowed transitions with optimistic concurrency/transactional guards, one logical terminal outcome, timestamps and reason. Unknown is distinct from failed; resolution may record later authoritative outcome. A run that stopped because of a budget or failed check is not successful. On restart recover queued work and persisted bookmarks; reconcile external executions; never assume unfinished local subprocess or side effect failed merely because host restarted. Interrupted model/tool calls require explicit recovery policy, preserve usage reservation; never automatically repeat ambiguous writes. Graceful shutdown stops admission, drains bounded work, cancels local requests and preserves durable state; no indefinite waits. Reconcile journals, workflow instances and events at startup. Operator can inspect unresolved work and mark/reconcile with documented evidence; no destructive reset required.

Sessions: persist versioned serialized MAF state and bounded history, correlate explicit session ID to a principal, authorized resource scope and compatible framework/provider configuration; no mandatory agent identity. Lock against concurrent mutation. Separate workflow lifecycle, ongoing delegation and optional conversational session. Artifacts and transcripts have configurable retention/size and restricted access. Redact secrets in diagnostics; store only required sensitive content with restrictive permissions, document residual risk and encryption/backup expectations. Do not include raw prompts/tool output in default logs or telemetry. Keep unresolved operations and required correlation receipts beyond ordinary retention.

## 12. Operations and deployment

Deliver self-contained Linux x64/ARM64 publish outputs, sample appsettings and workflow files, systemd user service example, setup/upgrade/backup/restore/diagnostic instructions. No production service install during implementation. Run as assigned non-root identity; explicit writable state/work roots and read-only configuration/skills. Use localhost binding by default; if callbacks arrive from another machine, require protected HTTPS ingress, separate callback authentication and configured route, not publicly exposed admin API. Do not configure live credentials, external environment or infrastructure without approval.

Health: liveness process, readiness database/config/workflow engine, optional integration health separate (external service outage must not disable other workflows). Expose structured run ID, workflow/version, call/activity counts, token usage, durations, suspended/queued/uncertain counts, callback lag, errors by reason, process resource usage. OpenTelemetry traces across admission, Elsa activity, MAF call, tool and external execution using correlation IDs; no raw secrets or excessive content. Bound log retention, telemetry queue and export overhead. Provide local inspection without requiring collector or network.

Resource qualification: target resource-constrained Linux ARM64 devices, including a representative 1 GiB system. Proposed engineering target: idle RSS <= 150 MiB; one representative active run peak <= 300 MiB, no OOM/swap thrash; these are provisional, not claimed measurements. Measure service/cgroup memory, CPU idle, startup, disk growth and latency over idle, repeated ordinary runs, suspended workflow and resume. Record framework-only and integration-enabled profiles. Measure native ARM64 on representative hardware before claiming suitability; if hardware unavailable, publish ARM64, test x64, state pending hardware evidence and report blockers rather than fabricate. Report token consumption and outcome on reproducible representative tasks rather than raw throughput alone. Avoid tuning by disabling required safety or persistence.

## 13. First-class observability and execution evidence

### 13.1 Two complementary planes

Instrument using .NET ActivitySource, Activity, Meter, structured logs and OpenTelemetry. Export via configurable OTLP or local diagnostics; no collector or network required for host operation. Separately maintain an application-owned durable execution journal and usage ledger, queryable locally while a run is active and after restart. OpenTelemetry may sample/drop/delay spans; required evidence must not depend on it. Journal writes at security, admission, side-effect and lifecycle boundaries are mandatory; fail closed on inability to persist required intent/evidence. Exporter failure is normally non-fatal, bounded and reported. Use common correlation IDs across planes rather than separate independent logging mechanisms.

Capture workflow definition/version, run/parent/subworkflow/instance IDs, activity ID and occurrence/attempt ID, session (if any), resource IDs/revisions, timestamp, monotonic per-run sequence, event type, outcome and duration. Maintain trace/span IDs and links across resumed work and external requests; do not assume a live span survives restart. Record provider/model, effective inference settings, input/cached/output/reasoning usage where available (avoid double-counting), reservation, latency, finish reason, call count, missing usage; tool schema revision, safe arguments/result projection, truncation, side-effect intent/outcome, failure category; context sizes and compaction; resource selection and denied access; external operation IDs, retries and observed uncertainty; interaction request/decision/actor category; budgets and termination. Record workflow branches and subworkflow composition explicitly. Record actual observable messages/tool evidence, not hidden model reasoning or fabricated chain of thought. Model-reported summaries are evidence of reported text, not proof of external effects.

### 13.2 Journal and query contract

Durable append-only required records; activity starts/results and budget/interaction transitions correlate with authoritative state. Transactional sequence allocation and append with state where same store permits; cross-store outbox/reconciliation where not. Live events are projections of journal and instrumentation; state-changing notifications only after commit. Distinguish durable records from best-effort bounded output deltas. Use stable cursor/sequence, typed event schema, filters (run, workflow/version, activity, type, time range, resource, outcome), pagination and explicit truncation/gap indicators. No implicit unbounded transcript injection into model context. Default capture metadata and safe summaries; optional scoped content capture with explicit operator policy, redaction, size/retention and access restrictions. Protect sensitive content at rest and in backups; never store credentials or expose raw provider auth. Do not claim redaction is complete; test secret fixtures and document residual risk. Preserve required audit records and unresolved correlations; high-volume content and deltas have shorter configurable retention. Bound storage growth, query cost, metrics cardinality and export queues.

### 13.3 Workflow introspection

Expose journal/trace and usage as authorized resource references and activity outputs: current/historical GetExecutionTrace, QueryExecutions, GetUsage, GetRemainingBudget, GetToolHistory, GetExecutionMetrics, plus annotations and custom metrics. Define structured results with as-of sequence/time, incomplete/unknown markers, actual vs estimated token usage and reserved vs consumed limits. Queries must work mid-run without waiting for root span completion. Scope historical queries to caller and explicit grants, including subworkflow and content access. Annotations are attributed append-only data, not corrections to immutable audit evidence. Custom metrics have bounded names/labels. All introspection calls count toward workflow activity/tool/resource limits; any inference analyzing traces uses normal inference budget. No recursive automatic self-review or mandatory adaptation; graph author decides how evidence affects execution. Demonstrate a workflow branching on observed tool failures or remaining budget and a separate bounded historical evaluation query. Operator sees traces via API/client without relying on a collector.

## 14. JSON-RPC WebSocket protocol and interaction broker

### 14.1 Transport and protocol

Expose authenticated `GET /v1/ws` upgrade using JSON-RPC 2.0 text messages. Versioned application contract separate from JSON-RPC version. Publish method schemas, error codes, event envelope and examples. Authenticate before upgrade using configured principal credentials over TLS for remote access; do not use URL query secrets. Check origin for browser clients as appropriate, authorize each command/subscription and revalidate on expiry/revocation. Bound frame/message sizes, outstanding requests, subscriptions, replay pages, outgoing queue and idle/heartbeat timeouts; reject malformed/binary messages, disable unsupported batch requests explicitly with documented behavior. Serialize socket writes, preserve JSON-RPC request IDs (string/number), correlate responses independently of run IDs, reject invalid params/methods with standard JSON-RPC errors and documented app codes. Disconnect slow clients rather than buffer unbounded data; workflows do not depend on connection lifetime. No secrets in stream or errors.

Methods (logical v1 contract):

| Method | Purpose |
|---|---|
| `initialize` | Negotiate application version/features and bounded limits |
| `run/submit`, `run/get`, `run/list`, `run/cancel` | Same durable admission/query/cancel as REST |
| `execution/subscribe` | Authorize run stream; specify last acknowledged sequence |
| `execution/unsubscribe` | Remove subscription only; does not cancel execution |
| `execution/replay` | Bounded retained event page or explicit gap |
| `interaction/list`, `interaction/get` | Pending/current interactions, including after reconnect |
| `interaction/respond` | Submit typed response, expected revision and idempotency key |
| `run/input` | Optional bounded input at explicitly supported safe checkpoints; never silently inject into in-flight provider request |

Use `execution/event` notification with structured envelope (`schemaVersion`, `eventId`, `runId`, `sequence` for durable events, `occurredAt`, `type`, `activityId`, `traceId`, bounded `payload`, durability marker). Event types include `execution.started`, `activity.started/completed/failed`, `resource.resolved`, `inference.started/delta/completed`, `tool.started/output/completed`, `interaction.requested/resolved/expired`, `execution.suspended/resumed/completed/failed/cancelled/uncertain`. Include safe status and evidence; output deltas are optional best-effort ephemeral messages with separate numbering or no durable cursor. Do not imply that a dropped delta is a missing durable sequence. Stream provider text only where qualified; always deliver lifecycle and final bounded output. No hidden reasoning streams.

Example request:

```json
{"jsonrpc":"2.0","id":43,"method":"execution/subscribe","params":{"runId":"run_456","afterSequence":182}}
```

Replay retained durable events after cursor in order and transition atomically to live delivery using a high-water mark and catch-up loop; no lost event between replay and subscription. Duplicates permitted across reconnect, deduplicate by event ID/sequence. If retention overtakes cursor, return explicit gap, earliest available sequence and instructions to fetch authoritative status, pending interactions and trace snapshot; do not silently resume as if complete. Client keeps last applied durable sequence, reconnects, resubscribes and refreshes pending interactions. A client disconnect must not cancel or repeat admitted work. Test concurrent event arrival, slow readers, reconnect and server restart. No total ordering across different runs required.

### 14.2 Interaction broker

Shared durable service available to activities, agents, tool executor and policy enforcement. An interaction is a typed request with unguessable ID, run/activity occurrence, kind (confirmation, choice, free text, schema-defined JSON), bounded title/description/options/schema, expected authority, revision, correlation, created/expiry time, state and outcome. Persist before notifying. Required human authorization is an independently verified principal/claim or operator mechanism; a model, ordinary runner credential or another workflow cannot impersonate a human. Separate run observation from response permission. Validate response schema, offered options, authority, current state/revision, expiry and cancellation. Bind approval to exact proposed operation and arguments digest, not a blanket grant. Any changed action requires new authorization. Redact or restrict sensitive prompts/responses; no credential input through ordinary interaction.

Example response:

```json
{"jsonrpc":"2.0","id":42,"method":"interaction/respond","params":{"interactionId":"int_123","expectedRevision":1,"response":"approve","idempotencyKey":"decision-123"}}
```

Transactional compare-and-set pending -> resolved/expired/cancelled, durable response and resume intent before acknowledgement. Identical idempotent retry returns same result; conflicting or stale response rejected, never resumes twice. Resolve expiry/cancel/response race with one authoritative transition. No auto-approve on timeout/disconnect; explicit reject/timeout branch or safe termination. Request remains discoverable without connected client. Audit decision and responder identity (safe projection). REST response and WebSocket response have identical semantics.

### 14.3 Durable workflow gates vs live agent interaction

Explicit RequestInput/RequestConfirmation/RequestChoice activities persist an Elsa bookmark and broker request, suspend and release active slots. Response or expiry is a durable event; reconcile crash windows between bookmark creation, request publication, receipt and resume. Early response retained until matching bookmark exists. Resume same pinned workflow once, branch on typed result. No inference while waiting. Policy-required confirmations must be enforced at the tool/resource boundary even if graph omits a gate; do not perform sensitive side effect before valid authorization. For low-level Inference/ExecuteTool composition, persist proposed tool call and resume through explicit continuation with matched result.

For high-level MAF Agent/tool calls, support bounded live interaction using broker while the call stack exists, with deadline/cancellation and no additional model calls while blocked. Live wait may retain an active slot; report distinction and bound resource use. Do not promise restart of arbitrary suspended call stacks. Where spike proves safe checkpoint/continuation, allow durable Agent interruption and fresh resume from serialized state with exact tool-call/result pairing; otherwise on process loss mark interrupted/uncertain, invalidate stale grants, preserve audit/usage, require explicit safe continuation. Explicit durable gates are mandatory regardless. Steering/input only at supported documented boundaries; reject unsupported request with structured error, no arbitrary live prompt mutation. External human-only approval remains external authority; local response cannot upgrade it.

### 14.4 Client and evidence

Ship a minimal CLI or scripted client demonstrating submit, subscribe, stream activity/model/tool events, list pending interactions, respond, cancel, disconnect/reconnect and query outcome. No UI required. Validate transport with actual WebSocket connections and deterministic fake providers. Document protocol versioning, auth, replay, interaction semantics, limitations and examples. Test both live and durable mechanisms; clearly report unsupported streaming or durable Agent continuation rather than claim it works.

## 15. Implementation sequence

1. **Framework spike:** qualify exact packages, core-only composition, resource data, MAF provider middleware/session, Elsa import/bookmark, WebSocket/replay and interaction checkpoint semantics; ARM64 publish.
2. **Host foundation:** validated module/resource configuration, policy, durable admission and run supervisor, journal/usage storage, auth, deterministic workflow and REST. Instrument from first slice.
3. **Composable activities:** dynamic resource selection, optional Inference/Agent, shared tools/context/skills, subworkflows, routed/parallel/explicit-loop examples and budget enforcement.
4. **Observable and interactive runtime:** journal queries as activities, OTLP, JSON-RPC streaming/replay, broker, explicit durable user gates and bounded live interaction, evidence-driven definition and client.
5. **Generic external delegation:** event inbox, HTTP module, external operation intents, callback reconciliation, suspension/resume, fake service and human-only boundary tests.
6. **Qualification and release:** cross-module, restart/fault, security, resource/ARM64 tests, packaging, operational docs and independent review.

Keep slices testable; implementer owns decomposition. Do not invent framework APIs; document qualified versions and blockers. Avoid speculative abstractions and duplication of Elsa/MAF facilities. Independent reviewer inspects current diff, safety invariants and actual evidence. Required live/hardware checks remain separate from review readiness; fake results never imply live qualification.

## 16. Acceptance criteria

Automate all criteria possible with deterministic test doubles, temporary state, actual HTTP host and real Elsa persistence; do not consume live model credits by default. Include unit, integration and end-to-end tests. Fault-inject at durable boundaries, not just happy path. Mark live/hardware criteria separately.

| ID | Acceptance test |
|---|---|
| A01 | Locked restore/build/test; actual MAF agent invokes approved typed function, saves and restores session; real Elsa executes and persists workflow. |
| A02 | Import two different lifecycle definitions, select each on unchanged binary, verify different call ordering/model alias/branch and pinned versions. |
| A03 | Custom declarative definition invokes raw model, receives tool requests without automatic execution, executes permitted tool explicitly, feeds result back and terminates; high-level standard uses MAF loop. |
| A04 | Fake provider repeated large contexts/tool loops cannot exceed configured call reservations; all inference paths including classifier/compaction/retry accounted; missing usage, cancellation and overshoot stop safely. |
| A05 | Budget and workflow/activity limits survive restart and suspension; no inference while waiting; deterministic infinite loop bounded. |
| A06 | Skill metadata is progressive; duplicate/path traversal/symlink rejected; protected skill/instruction files cannot be modified under deployed agent identity; skill text cannot grant tools. |
| A07 | Agent function and Elsa activity share policy; denied tools, malformed arguments, disallowed paths/commands/origins, redirect and excessive outputs rejected; secrets not leaked in fixtures/logs. |
| A08 | Local timeout/cancel handles process group; oversized output bounded; uncertain side-effect intent not replayed after crash. |
| A09 | Identical concurrent run submissions share one durable ID/start, changed payload conflicts; killed after admission before response then recovered without duplicate start. |
| A10 | Independent HTTP client exercises native workflow admission (no model required), capability discovery, authentication, polling and accurate success/failure/unknown mapping. |
| A11 | Native delegated workflow suspends; second run completes while waiting; restart then valid event resumes same version once. No provider calls during wait. |
| A12 | Fake external service exercises configured create/status/result operations; durable keys reused after lost response; no duplicate external task; unknown outcome retained. |
| A13 | Callback HMAC exact-byte verification, freshness, wrong identity, duplicate/out-of-order/early event, crash after receipt before resume, concurrent polling and callback, authoritative status and single logical resume. |
| A14 | Approval/input branch preserves external service human-only boundary, stale checkpoint refused, no automatic grants, connection loss does not trigger a duplicate task; final history gaps explicit. |
| A15 | Bounded request handoff commits durable continuation before reporting handled, subsequent request processes while external task runs, continuation result independently observable; or explicitly document full-lifecycle-only limitation as defined in section 9 (not a passed full handoff). |
| A16 | Recovery of queued admission/bookmark, ambiguous tool/model/external operation, cancellation race and graceful shutdown; no manufactured success or silent duplicate side effect. |
| A17 | Auth, principal scoping, workflow import allowlist, current security revocation, configuration validation and isolated session correlation enforced. |
| A18 | Schema migration on isolated DB, backup/restore, single writer, bounded retention preserving unresolved records; documented operator recovery. |
| A19 | Linux x64 and ARM64 self-contained publish, systemd example, smoke test x64 and native ARM64 if available; recorded resource results and limitations. |
| A20 | Documentation, OpenAPI, example definitions/config, ADRs, reproducible commands and independent review complete; no product-specific external integration or organisational assumptions in core. |
| A21 | Core-only host starts and executes deterministic definition with no inference module, model, agent identity, session or credential; dependency test verifies core has no AI SDK dependency. |
| A22 | Discover authorized typed resource metadata; choose skills/tools/models dynamically using constrained output, compose transient bundle, consume in Agent; catalogue unchanged, invalid/revoked IDs denied and effective revisions journaled. |
| A23 | Chain and fan-out/fan-in distinct Inference configurations and reusable pinned subworkflow; explicit session isolation; cumulative parallel budget reservations cannot overspend. |
| A24 | Durable journal records activity occurrences, resource choices, model/tool attempts and outcomes; correlation survives restart; trace/usage queries work mid-run with collector absent; sampled telemetry does not remove required evidence. |
| A25 | Evidence-driven workflow branches on usage/tool failures; authorized historical query and annotations work, unauthorized access and unbounded queries rejected; actual/estimated/unknown usage distinguished. |
| A26 | Actual authenticated WebSocket JSON-RPC client submits run, receives structured lifecycle and bounded output, queries/cancels through same service as REST; invalid frames, IDs, methods, auth and capacity handled. |
| A27 | Disconnect/reconnect replay with concurrent live append, duplicate event, retention gap, slow client and host restart; no durable event lost or double-applied; ephemeral output explicitly distinguished. |
| A28 | Explicit confirmation, choice and structured/free-text input gates suspend without inference, release slot, persist across restart and resume same pinned version once; early response and crash windows reconciled. |
| A29 | Duplicate identical responses idempotent; conflicting, stale, expired and unauthorized responses rejected; response/cancel/expiry race yields one result; no automatic grants. |
| A30 | Policy-required confirmation enforced when graph omits gate; exact operation digest bound, altered operation rejected; human-only checkpoint cannot be granted by model/runner principal. |
| A31 | Bounded live Agent/tool interaction demonstrated, no inference during wait, client disconnect handled; restart safely interrupts or resumes proven checkpoint, stale grant invalidated, no duplicate side effect; unsupported steering explicitly rejected. |
| A32 | Query/stream redaction, capture policy, cursor limits, bounded storage/export queues, principal scoping, revocation and journal failure behavior verified. |
| L01 | Separately authorised live OpenAI bounded smoke run with reported usage and cost caveats; no automatic live CI. |
| L02 | Optional separately authorised live external-service task and verified callback/resume; record actual result and history completeness. |
| L03 | Native ARM64 resource and restart test on representative constrained hardware; record results and limitations. |

## 17. Required deliverables

- Source solution, reproducible locked dependencies, CI for build/format/test and Linux publish; no API keys or live services required for default suite.
- Versioned sample workflows, core-only and module-enabled config schema/examples, resource schemas and skill example, generic HTTP integration config, documented tool/activity catalogue and extension contract.
- Architecture/decision notes, REST OpenAPI and JSON-RPC method/event schemas, reconnecting client example, interaction and journal/query contracts, threat model and failure/recovery matrix, operational runbook and systemd service, test/qualification report mapped to criteria.
- Independent review findings and resolution evidence; explicit unsupported features, resource measurements, known risks, deferred live tests and suggested next iteration.

The release is ready for review when the mandatory automated criteria are satisfied (or any permitted exception is explicitly recorded), no material unresolved safety defects remain, and the artifact can be built and exercised by another engineer. Production readiness requires separate live/hardware evidence and authorisation. The central demonstration is composing deterministic or agentic lifecycles, dynamically selecting resources, inspecting evidence and interacting with durable workflows, without changing host code or bypassing operational limits.

## 18. Reference contracts and technical sources

- Microsoft Agent Framework: [ChatClientAgent](https://learn.microsoft.com/en-us/dotnet/api/microsoft.agents.ai.chatclientagent?view=agent-framework-dotnet-latest), [middleware](https://learn.microsoft.com/en-us/agent-framework/concepts/agents/middleware/?pivots=programming-language-csharp), [chat middleware](https://learn.microsoft.com/en-us/agent-framework/agents/middleware/chat-middleware), [pipeline](https://learn.microsoft.com/en-us/agent-framework/agents/agent-pipeline). Validate exact pinned package APIs in spike.
- Elsa 3: [workflow definitions](https://docs.elsaworkflows.io/), [custom/blocking activities](https://docs.elsaworkflows.io/extensibility/custom-activities), [persistence](https://docs.elsaworkflows.io/guides/persistence), [database configuration](https://docs.elsaworkflows.io/getting-started/database-configuration).

- JSON-RPC 2.0: [specification](https://www.jsonrpc.org/specification); WebSocket: [RFC 6455](https://www.rfc-editor.org/rfc/rfc6455). Application replay and interaction semantics are specified here, not supplied by these protocols.
- OpenTelemetry: [ .NET instrumentation](https://opentelemetry.io/docs/languages/dotnet/) and [.NET distributed tracing](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/distributed-tracing). Validate exact package APIs in the spike.
