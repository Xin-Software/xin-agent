# API v1

REST, JSON-RPC and SSE project the same owner-authorized execution records. See [OpenAPI](openapi.json) and the [JSON-RPC envelope schema](rpc.schema.json). Local examples and setup are in [operations](operations.md).

### JSON-RPC

Upgrade GET /v1/ws with Authorization: Bearer TOKEN. The endpoint accepts native clients with no Origin header. Send one JSON-RPC 2.0 text object per message, with a string or numeric id. Call initialize first. Batch, binary frames and client notifications are unsupported. Incoming messages are limited to 64 KiB, with a 112 KiB exception for operator package uploads. There are four subscriptions per socket, a five-minute receive timeout and a five-second send deadline.

| Method | Parameters | Result |
|---|---|---|
| initialize | {} | Version, feature and capacity information |
| workflow/manage/{action} | Operator-only management request, described below | Draft, catalog, validation or publication result |
| execution/list | Optional after, limit, workflow, status | Execution page, newest first |
| execution/detail | executionId | Execution, pinned revision, terminal application outcome, operational case and checkpoint observation |
| execution/occurrences | executionId, optional after, limit | Occurrence page, oldest first |
| execution/occurrence | executionId, occurrenceId | Lifecycle, operational behavior, provenance and owner/background phases |
| execution/value-evidence | executionId, occurrenceId, direction, portId | Availability, logical value, successful contract where defined, operational case |
| execution/models, execution/tools | executionId, optional after, limit | Model attempts or tool admissions, including callable tools |
| execution/model-evidence | executionId, invocationId, direction (request/response) | Bounded optional structured messages and evidence availability |
| execution/tool-evidence | executionId, invocationId | Bounded optional registered-tool result evidence |
| execution/expire-evidence | executionId | Expire optional evidence for a settled owned execution; rejects active/uncertain state |
| workflow/list, run/list | {} | Bounded collection |
| workflow/default | workflow or {} to clear | Saved preference |
| session/start | Optional workflow | New session or selectionRequired with choices |
| session/list | optional archived boolean (default false) | Up to 100 sessions in the selected archive view |
| session/rename | sessionId, title | Set the owned session’s display title (up to 96 characters) |
| session/archive | sessionId, archived | Move the owned session between active and archived lists. Runs and pins remain accessible. |
| session/get | sessionId | Session workflow and revision |
| run/submit | input.value for typed workflows, idempotencyKey, optional workflow, workflowVersion and sessionId | Persisted run or selectionRequired |
| run/get, run/cancel | runId | Current run |
| execution/subscribe | executionId, optional previews | Acknowledgment followed by current and changed record invalidations |
| execution/unsubscribe | executionId | Whether a subscription was removed |
| interaction/list | Optional runId | Current requests, pending first |
| interaction/get | interactionId | Current decision and revision |
| interaction/respond | interactionId, expectedRevision, response, idempotencyKey | Persisted decision |
| resource/list | {} | Available resource metadata |
| execution/metrics | runId | Execution budget, usage and incompleteness snapshot |
| execution/history | workflow, optional limit (1–32) | Owned historical outcomes |
| execution/annotate | runId, note | Attributed append-only note |
| usage/get | runId | Calls, reservations, reported tokens and unsettled count |
| run/input | runId | Unsupported checkpoint error. Use interaction/respond for an offered input gate |

Record pages use opaque keyset cursors: `items` and `nextCursor`. Default limit is 50, maximum 100. Cursors are scoped to the execution and record category. REST equivalents are `/v1/executions`, `/v1/executions/{id}`, and its `/occurrences`, `/occurrences/{occurrence}`, `/models`, `/tools` resources. Evidence is retrieved separately at `/occurrences/{occurrence}/evidence/{direction}/{port}`, `/models/{invocation}/evidence/{direction}`, and `/tools/{invocation}/evidence`. POST `/expire-evidence` is a command, not an inspection query.

`execution/changed` carries `{executionId, revision, status}`. Revision advances in the record transaction; it is an invalidation token, not a durable event sequence or a native checkpoint assertion. Every subscription receives current state, including reconnects with no intervening changes. Fetch authoritative records on invalidation. For reconciliation, subscribe first, fetch the current records, then refresh on further invalidations; periodic refresh is safe. No global ordering or exact transient replay is promised.

REST SSE uses GET `/v1/executions/{id}/changes` with `records` and optional `preview` events. It remains open until disconnected. `execution/preview` carries `{executionId, kind, text, provisional:true}`; previews are bounded, non-durable and not used for correctness. The old journal, trace, replay and sequence-cursor endpoints are removed.

Evidence availability is one of available, notCaptured, redacted, truncated, expired or unavailable. Missing evidence does not imply missing execution. Requests and responses are independently bounded to 64 KiB; oversized evidence is marked truncated without malformed partial JSON. Working values and mandatory receipts are unaffected. An evidence reference confers no authority. Record completion, native checkpoint observation and settled side effects are distinct facts.

### Workflows and authorities

The table describes bundled example workflows enabled by XIN_EXAMPLE_WORKFLOWS=1. Installed modules and server-published revisions determine the workflows a caller can actually select.

| Workflow | Inputs and behavior |
|---|---|
| echo | Returns input.prompt deterministically |
| confirm | Operator chooses approve or reject. Approval returns the original prompt |
| text, choice, structured | Owner or operator replies with a bounded string, draft/review, or an object containing a string answer. The structured workflow returns serialized JSON in result |
| skill | With configured skills, reads the registered skill named by the prompt |
| local | With configured tools, prompt is an encoded JSON object with operation list, read, write or command. Files are scoped to the run or its explicit session |
| wait-event | Optional. A verified input.available event provides the output |
| delegate | Optional. Creates a task at a configured origin, waits for authoritative status and retrieves the configured result |
| inference, agent | Optional AI host. One low-level call or a MAF tool loop |
| tool-loop | Raw inference proposes service_name, a separate activity validates and executes it, and a final inference receives the matched result |
| routed | Prompt is an encoded object with model, prompt and optional skill. The agent consumes a run-scoped selection |
| parallel-review, chain | Two model configurations join, or a second pinned inference workflow consumes the first result |
| classified | A budgeted classifier selects an approved bundle and Elsa branches between default and review agents |
| composed | Catalogue metadata guides model and skill selection. A scoped agent uses the bundle, then an independent review call assesses its result |
| synthesized-review | Two bounded inference branches join and a third inference consumes their combined results |
| budget-review | An Elsa condition evaluates a remaining-budget observation before inference |
| live-agent | MAF blocks at the service_name tool boundary on exact-operation approval. A host restart invalidates the outstanding continuation |

Decisions use expected revision 1 and a fresh operation key. An identical retry returns the saved response. Conflicting, expired and cancelled decisions return a conflict. Durable gates last up to an hour. Live approval has a 45-second deadline and may retain the execution slot. A runner credential cannot approve either confirmation workflow. Input and choice workflows allow their owner to respond.

### Webhooks

POST /v1/events uses XIN_EVENT_SECRET independently of bearer auth. Include Xin-Timestamp (decimal Unix seconds), Xin-Event-Id (32 hexadecimal UUID characters) and Xin-Signature (hex HMAC-SHA256). Sign UTF-8 timestamp, a period, event ID, another period, then the exact transmitted body bytes. The permitted clock difference is 300 seconds. Header IDs and timestamps must equal the body fields. Retransmit identical bytes within that window.

```json
{"schemaVersion":1,"eventId":"1f3bd1272cd345a294fa78ae1569b460","source":"configured-source","type":"input.available","timestamp":1700000000,"runId":"RUN_ID","payload":{"value":"ready"}}
```

input.available addresses only wait-event workflows. task.changed takes an empty payload and requests an authoritative status poll for an existing delegate run. A callback cannot approve a checkpoint, change an origin, or establish remote completion. Duplicate receipts are idempotent. Reuse of an event ID with different signed content returns 409. Signatures that are invalid or stale return 401.

### External delegation

GET /v1/runs/{id}/external returns the configured contract revision, external identifier and latest observed human-only checkpoint. Remote history completeness is reported explicitly. A human-only checkpoint must be acted on at the external service. A locally submitted interaction response cannot close it.


GET and POST /v1/runs/{id}/metrics read and append a bounded custom metric (name and numeric value). GET /v1/operator/runs/{id} and POST /v1/operator/runs/{id}/reconcile require operator authority. Reconciliation inspects existing pinned Elsa state. Ambiguous effects or absent independent evidence return a conflict.

An external contract may offer ordinary input with inputState, respond and checkpointField. POST /v1/runs/{id}/external/input accepts checkpoint, response and idempotencyKey with operator authorization. Xin reads current remote status, rejects a stale or human-only checkpoint, persists the intent and sends a conditional write with If-Match and a stable key. Configure this operation only for a service that enforces both preconditions. A 202 receipt signifies acceptance of the write. The run remains suspended until authoritative completion.

The source name defaults to configured-source and can be set using XIN_EVENT_SOURCE. XIN_PREVIOUS_EVENT_SECRET enables key rotation overlap. Event IDs are scoped by source. Use XIN_PROFILES for registered model, skill and instruction bundles. Use the authorised history, trace and metrics endpoints for bounded execution inspection.

A source configured with XIN_EVENT_TOKEN can submit the same envelope to POST /v1/events using its bearer token, Xin-Event-Id and Xin-Timestamp. The freshness, source binding and deduplication rules apply to both transports. Send exactly one of Authorization and Xin-Signature. Runner and operator credentials have no source authority.

Dynamic model and resource selections are typed activity bindings, bounded by configured resources and effective execution authority. Invalid selections fail validation or execution; they do not silently fall back to a different resource.

Human activities use native Elsa bookmarks with typed, persisted prompts and response contracts. Restart preserves the original prompt, activity occurrence, authority and response type. Publish the editable definition in `examples/workflows/approve-request.json` through the workflow management API; the server produces the pinned native execution definition.

An operator can request upstream cancellation at POST /v1/runs/{id}/external/cancel with an idempotencyKey if the endpoint configuration declares cancel and cancelledState. A 202 acknowledges the request. Polling must observe the configured cancelledState before the run ends as cancelled. An ambiguous write is recorded and never silently retried. The normal run cancellation endpoint controls the local execution.

Provider connections and model identifiers are configured on Agent and Inference activities. Session creation accepts workflow and workspace selection; it does not accept a model override. Credentials remain on the server.

Declare each variable's schema and run/session scope in workflow data. Set Variable selects that declaration and validates every assignment. Missing, null and default values remain distinct; reading an uninitialised required value fails. Session initial values are applied once, and successful completion atomically commits staged values with the session revision. Child invocations receive only explicitly bound inputs, not the parent's complete session state.

session/transcript accepts sessionId and returns the most recent 16 turns in chronological order, scoped to their owner. Each turn contains runId, prompt, result, state and up to 32 tool/interaction activity labels. session/attach accepts sessionId, name and text for a workspace-agent session. Attachments are bounded to 32 files and 8 KiB per file; identical content can be submitted again. These RPC methods expose private session data and require the owning principal.

### Workflow management

Call `workflow/manage/{action}` over JSON-RPC or POST the same JSON parameters to `/v1/workflows/manage/{action}` with the operator credential. The runner catalog contains published definitions. Drafts, test sessions and revision history belong to the service.

| Action | Parameters | Result |
|---|---|---|
| list | Empty object | Workflow IDs, file diagnostics, block descriptors, model profiles and tools |
| get | id | Published revision and editable design, current draft and history; legacy definitions include their source |
| save | id, revision, published, design | Persisted draft with a new revision; use revision 0 for a new draft |
| check | id, revision, published | Validation errors; an empty array means the graph is valid |
| try | id, revision, published, optional workspaceId | Operator-owned test session pinned to this draft snapshot |
| publish, unpublish | id, revision, published | Publish the reviewed draft, or remove the current published file while retaining the draft |
| revision | id, version | Native published definition and its editable projection when available |
| discard | id, revision, published | Discard the draft |
| rebase | id, revision, published | Acknowledge a comparison with a changed publication and update the draft base |

The `published` parameter holds the expected published content revision, or null when the workflow is unpublished. An unexpected draft revision or published base returns a conflict. Duplication saves a copy under a new ID. Restoration saves the projection of a selected revision as a draft. The entry descriptor is returned with workflow and session metadata. For a non-interactive entry omit `input` on run submission. For an interactive entry supply `input.prompt` with the text or selected label. An operator can authorize a Confirmation entry for a runner session with `run/authorize-entry`. Subsequent human requests use the normal interaction API. A graph can have several pending requests per run; consume them in queue order.

Servers advertising `per-tool-workflow-bindings` support per-revision argument ownership. The authoring catalogue exposes each callable’s resolved logical `inputSchema` alongside its input and output descriptors. A typed Agent or Inference row accepts `toolArguments`, a map from selected revision-qualified tool identifiers to maps of property names and typed bindings. The server checks these bindings at publication. Existing single-callable rows can retain `boundArguments`. The Inference publication check also verifies that every selectable callable output fits the declared response contract.

## Callable workflow runs

RPC `execution/children` takes `executionId` and optional `after`/`limit`. REST provides `GET /v1/executions/{id}/children`. Both return bounded `items`/`nextCursor` pages of immediate invocation edges in admission order, including parent, root, child, visit, key, binding, state and output. Use the child run ID with the existing inspection and cancellation operations. The run-scoped interaction list includes descendant requests. Usage includes the subtree by default. Set RPC `inclusive` or the REST usage query parameter `inclusive` to false for direct usage. See the [callable workflow guide](workflow-invocation.md).

Named connections appear as granted `provider` resources. `models/list` takes a `provider` connection name. REST provides `GET /v1/models/{provider}?refresh=true` for explicit refresh. Both return the connection name, status and model list. A successful empty list or incomplete capability metadata permits manual model entry.

When `initialize.features` contains `execution-topology`, call `execution/topology` with an owned `runId` to inspect the pinned revision's entry, activities and named route destinations. The result contains `workflowVersion` and `design`. Native definitions without an authoring projection return a null design. This read operation omits activity configuration, prompts, route values and resource grants.

Servers advertising `model-evidence` expose separate bounded request and response evidence associated with mandatory attempts. Known credentials are redacted before storage. Transport headers, opaque provider metadata and hidden reasoning are excluded. Disabling or expiring evidence does not affect attempt correlation, accounting or conversation state.


### Registered tools and workspaces

Negotiate registered-tools, session-workspaces and tool-artifacts independently. tool/list returns the principal's visible functions as resources with versioned descriptors, input/output schemas, implementation and policy metadata. Its id is the selection binding, including the command prefix or callable workflow revision where applicable. workflow/manage/list includes toolDescriptors for authoring.

session/start accepts optional workspaceId, an authorised resource identifier. The session records that selection and its revision. The operator-only workflow/manage/tool-test-session takes tool and optional workspaceId and returns a pinned session. Submit the tool argument object as the JSON text of input.prompt using ordinary run/submit with a fresh idempotency key. The same action is available at POST /v1/workflows/manage/tool-test-session. Tool tests can produce real side effects.

execution/artifacts takes runId. execution/artifact takes runId, artifactId and an optional zero-based character offset; each page contains up to 4,096 characters. Both enforce run ownership. Use execution/subscribe to invalidate inspection views; query occurrences, tools, model invocations, interactions and artefacts directly.


With assistant-previews negotiated, execution/subscribe accepts previews=true. Transient execution/preview notifications carry executionId, kind (assistant.preview or process.preview), text and provisional=true. The HTTP execution stream emits the same payload as a preview event without an SSE id. Replace the preceding preview and do not treat previews as record revisions. Consumers must use the terminal snapshot for the authoritative result.

### Operator tool registration

Servers with the local tools module advertise `tool-registration`. Authenticated operators may call `tool/register` with a base64 `manifest` (up to 16 KiB decoded) and, for a manifest with an entry file, its plain `filename` and base64 `implementation` (up to 64 KiB decoded). This method accepts an operator frame up to 112 KiB. The existing 64 KiB limit applies to other requests.

The response contains the tool `id`, content `revision` and `restartRequired`. Repeating an identical registration is safe. A different revision under an occupied name is rejected. Registration persists the package without executing it, changing resource grants or restarting the host.

See [Typed workflows and shared contracts](typed-workflows.md) for catalogue administration, value semantics, development-state reset and editable examples.

Execution record refinement semantics:

- A revision invalidates the execution's public projection. Child status and terminal result changes invalidate the child and its immediate parent (including callable-tool inspection). Interaction changes and usage reservation/settlement invalidate ancestors because interaction queries and inclusive usage expose descendants. Ordinary child occurrences, checkpoint observations and optional evidence do not invalidate unrelated ancestors. Each affected execution advances once per committed transaction; rollback advances none.
- `nativeCheckpointObservedAt` is the latest **observed successful** native checkpoint, not a watermark for `record_revision`. An occurrence may describe later work whose native save failed. Persisted observations, native working-state durability, settled operation receipts, consumed results, and committed terminal outcomes are separate facts. A timestamp never authorizes replay of an unsettled or uncertain operation.
- Occurrence `provenance` uses explicit nullable fields: `origin`, `contributions`, `recovery`, `cancellationRequest`, `cancellationSettlement`, and `compaction`. Contributions contain stable input IDs, operational cases and evidence references. Cancellation request metadata may include a stable Race winner. `phases` contains nullable `dispatch`, `background`, and `delivery` observations (`status`, `observedAt`, `durationMs`). These are observations of one occurrence, not separately admitted operations. `modelBinding` exposes the observed effective configuration; only provider-specific options remain extensible structured data. Schemas are in OpenAPI and the RPC schema definitions.

Model reservation also invalidates executions sharing the root call budget: `execution/metrics.remainingCalls` exposes that shared budget on descendants and siblings. Settlement invalidates ancestors for inclusive usage; optional model evidence remains local. This is projection-specific invalidation, not general ancestor or tree propagation.
