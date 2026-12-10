# API v1

REST, JSON-RPC and SSE share the same run records, authorization decisions and journal. See [OpenAPI](openapi.json) and the [JSON-RPC envelope schema](rpc.schema.json). Local examples and setup are in [operations](operations.md).

### JSON-RPC

Upgrade GET /v1/ws with Authorization: Bearer TOKEN. The endpoint accepts native clients with no Origin header. Send one JSON-RPC 2.0 text object per message, with a string or numeric id. Call initialize first. Batch, binary frames and client notifications are unsupported. Incoming messages are limited to 64 KiB, with a 112 KiB exception for operator package uploads. There are four subscriptions per socket, a five-minute receive timeout and a five-second send deadline.

| Method | Parameters | Result |
|---|---|---|
| initialize | {} | Version, feature and capacity information |
| workflow/manage/{action} | Operator-only management request, described below | Draft, catalog, validation or publication result |
| execution/model-calls | runId | Ordered attempts for this owned run with block, visit number and prompt availability |
| execution/model-prompt | runId, attemptId | Ordered request instructions, message parts and tool definitions for one recorded attempt |
| execution/blocks | runId | Per-visit titles, resolved input and comparison operand where evaluated, and recorded output for an owned run |
| workflow/list, run/list | {} | Bounded collection |
| workflow/default | workflow or {} to clear | Saved preference |
| session/start | Optional workflow | New session or selectionRequired with choices |
| session/list | optional archived boolean (default false) | Up to 100 sessions in the selected archive view |
| session/rename | sessionId, title | Set the owned session’s display title (up to 96 characters) |
| session/archive | sessionId, archived | Move the owned session between active and archived lists. Runs and pins remain accessible. |
| session/get | sessionId | Session workflow and revision |
| run/submit | input.prompt, idempotencyKey, optional workflow, workflowVersion and sessionId | Persisted run or selectionRequired |
| run/get, run/cancel | runId | Current run |
| execution/replay | runId, optional afterSequence | Up to 64 events, oldest first |
| execution/subscribe | runId, optional afterSequence | Acknowledgment followed by execution/event notifications |
| execution/unsubscribe | runId | Whether a subscription was removed |
| interaction/list | Optional runId | Current requests, pending first |
| interaction/get | interactionId | Current decision and revision |
| interaction/respond | interactionId, expectedRevision, response, idempotencyKey | Persisted decision |
| resource/list | {} | Available resource metadata |
| execution/trace, execution/metrics | runId, optional afterSequence on trace | Evidence page or current counters |
| execution/history | workflow, optional limit (1–32) | Owned historical outcomes |
| execution/annotate | runId, note | Attributed append-only note |
| usage/get | runId | Calls, reservations, reported tokens and unsettled count |
| run/input | runId | Unsupported checkpoint error. Use interaction/respond for an offered input gate |

Replay retains a 128-event live window per run. The full journal remains queryable in bounded pages at GET /v1/runs/{id}/trace. Trace queries accept eventType, activityId, workflow, workflowVersion, from, until, resourceId and outcome filters. Use UTC timestamps for the inclusive time range. Outcome matches the event type suffix, such as completed. Resource ID matches resource.resolved events. RPC returns -32009 with earliestSequence when a cursor precedes the window. A live subscriber that falls behind receives execution/gap. A client must fetch status, trace and pending interactions before resubscribing. afterSequence means the last applied durable event. Polling committed rows with the same cursor for replay and live delivery avoids a separate handoff queue. IDs are stable across reconnect. Per-run sequences start at one. There is no inter-run ordering.

A REST caller can use GET /v1/runs/{id}/stream?afterSequence=N for server-sent events. After a disconnect, supply the last applied sequence. The stream closes on a terminal event. User prompts, model reasoning, file contents and credentials are excluded from journal payloads. A run's authorized result endpoint can contain user or model content.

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

The source name defaults to configured-source and can be set using XIN_EVENT_SOURCE. XIN_PREVIOUS_EVENT_SECRET enables key rotation overlap. Event IDs are scoped by source. Use XIN_PROFILES for registered model, skill and instruction bundles. Inspect examples/profiles.json and examples/workflows/history.json for profile selection and bounded historical evaluation.

A source configured with XIN_EVENT_TOKEN can submit the same envelope to POST /v1/events using its bearer token, Xin-Event-Id and Xin-Timestamp. The freshness, source binding and deduplication rules apply to both transports. Send exactly one of Authorization and Xin-Signature. Runner and operator credentials have no source authority.

The classifier accepts the registered default or review model, an optional registered skill and the read-only service_name tool. A malformed or out-of-policy selection records resource.selection_fallback and uses the default model with no skill. It makes one selection attempt. Transport failures or missing usage stop the run.

A local definition may include one durable human gate using Elsa.Event with a literal eventName of xin.confirm, xin.choice, xin.text or xin.structured. At admission Xin persists the activity ID and gate kind alongside the pinned version. Restart and re-import preserve the original authorization and reply type. See examples/workflows/approve-request.json.

An operator can request upstream cancellation at POST /v1/runs/{id}/external/cancel with an idempotencyKey if the endpoint configuration declares cancel and cancelledState. A 202 acknowledges the request. Polling must observe the configured cancelledState before the run ends as cancelled. An ambiguous write is recorded and never silently retried. The normal run cancellation endpoint controls the local execution.

workflow/list and initialize include modelProfiles for each workflow. session/start and REST POST /v1/sessions accept an optional modelProfile alias. Session responses include the pinned modelProfile metadata, or null for a workflow-managed model. Model IDs and profile revisions are safe to display. Credentials stay on the server.

Authored `Set variable` rows accept `variableScope` of `run` (default) or `session`. The descriptor advertises the field when supported. Use `{{vars.counter}}` for a run variable and `{{vars.session.counter}}` for a session variable declared by a session-scoped assignment in the workflow. Session values are text. Before the first assignment, reading returns empty text and numeric addition starts at zero. Within a turn, assignments are immediately visible. Successful run completion atomically commits the values with the session revision. Runs without a session, including child invocations, have private values for the duration of that run.

session/transcript accepts sessionId and returns the most recent 16 turns in chronological order, scoped to their owner. Each turn contains runId, prompt, result, state and up to 32 tool/interaction activity labels. session/attach accepts sessionId, name and text for a workspace-agent session. Attachments are bounded to 32 files and 8 KiB per file; identical content can be submitted again. These RPC methods expose private session data and require the owning principal.

### Workflow management

Call `workflow/manage/{action}` over JSON-RPC or POST the same JSON parameters to `/v1/workflows/manage/{action}` with the operator credential. The runner catalog contains published definitions. Drafts, test sessions and revision history belong to the service.

| Action | Parameters | Result |
|---|---|---|
| list | Empty object | Workflow IDs, file diagnostics, block descriptors, model profiles and tools |
| get | id | Published revision and editable design, current draft and history; legacy definitions include their source |
| save | id, revision, published, design | Persisted draft with a new revision; use revision 0 for a new draft |
| check | id, revision, published | Validation errors; an empty array means the graph is valid |
| try | id, revision, published, optional modelProfile | Operator-owned test session pinned to this draft snapshot |
| publish, unpublish | id, revision, published | Publish the reviewed draft, or remove the current published file while retaining the draft |
| revision | id, version | Native published definition and its editable projection when available |
| discard | id, revision, published | Discard the draft |
| rebase | id, revision, published | Acknowledge a comparison with a changed publication and update the draft base |

The `published` parameter holds the expected published content revision, or null when the workflow is unpublished. An unexpected draft revision or published base returns a conflict. Duplication saves a copy under a new ID. Restoration saves the projection of a selected revision as a draft. The entry descriptor is returned with workflow and session metadata. For a non-interactive entry omit `input` on run submission. For an interactive entry supply `input.prompt` with the text or selected label. An operator can authorize a Confirmation entry for a runner session with `run/authorize-entry`. Subsequent human requests use the normal interaction API. A graph can have several pending requests per run; consume them in queue order.

Servers advertising `per-tool-workflow-bindings` support per-revision argument ownership. The authoring catalogue exposes each callable’s resolved logical `inputSchema` alongside its input and output descriptors. A typed Agent or Inference row accepts `toolArguments`, a map from selected revision-qualified tool identifiers to maps of property names and typed bindings. The server checks these bindings at publication. Existing single-callable rows can retain `boundArguments`. The Inference publication check also verifies that every selectable callable output fits the declared response contract.

## Callable workflow runs

RPC `execution/children` takes `runId`. REST provides `GET /v1/runs/{id}/children`. Both return immediate invocation edges in admission order, including parent, root, child, visit, key, binding, state and output. Use the child run ID with the existing inspection and cancellation operations. The run-scoped interaction list includes descendant requests. Usage includes the subtree by default. Set RPC `inclusive` or the REST usage query parameter `inclusive` to false for direct usage. See the [callable workflow guide](workflow-invocation.md).

Named connections appear as granted `provider` resources. `models/list` takes a `provider` connection name. REST provides `GET /v1/models/{provider}?refresh=true` for explicit refresh. Both return the connection name, status and model list. A successful empty list or incomplete capability metadata permits manual model entry.

When `initialize.features` contains `execution-topology`, call `execution/topology` with an owned `runId` to inspect the pinned revision's entry, activities and named route destinations. The result contains `workflowVersion` and `design`. Native definitions without an authoring projection return a null design. This read operation omits activity configuration, prompts, route values and resource grants.

Servers advertising `model-prompts` persist model request content atomically with the attempt reservation. Each part has a role, text, and optional structured data. Known credentials are redacted. Transport headers, opaque provider metadata and hidden reasoning are excluded. Old attempts have no prompt snapshot. Content is available through owner-scoped inspection, separate from replay, streaming and telemetry.


### Registered tools and workspaces

Negotiate registered-tools, session-workspaces and tool-artifacts independently. tool/list returns the principal's visible functions as resources with versioned descriptors, input/output schemas, implementation and policy metadata. Its id is the selection binding, including the command prefix or callable workflow revision where applicable. workflow/manage/list includes toolDescriptors for authoring.

session/start accepts optional workspaceId, an authorised resource identifier. The session records that selection and its revision. The operator-only workflow/manage/tool-test-session takes tool and optional workspaceId and returns a pinned session. Submit the tool argument object as the JSON text of input.prompt using ordinary run/submit with a fresh idempotency key. The same action is available at POST /v1/workflows/manage/tool-test-session. Tool tests can produce real side effects.

execution/artifacts takes runId. execution/artifact takes runId, artifactId and an optional zero-based character offset; each page contains up to 4,096 characters. Both enforce run ownership. Use execution/subscribe and execution/replay to observe tool proposals, starts, approvals, evidence, failures, artefact creation and context compaction.


With assistant-previews negotiated, execution/subscribe accepts previews=true. Transient execution/preview notifications carry runId, type (assistant.preview or process.preview) and text. The HTTP execution stream emits the same payload as a preview event without an SSE id. Replace the preceding preview and keep the journal cursor unchanged. Consumers must use the terminal snapshot for the authoritative result.

### Operator tool registration

Servers with the local tools module advertise `tool-registration`. Authenticated operators may call `tool/register` with a base64 `manifest` (up to 16 KiB decoded) and, for a manifest with an entry file, its plain `filename` and base64 `implementation` (up to 64 KiB decoded). This method accepts an operator frame up to 112 KiB. The existing 64 KiB limit applies to other requests.

The response contains the tool `id`, content `revision` and `restartRequired`. Repeating an identical registration is safe. A different revision under an occupied name is rejected. Registration persists the package without executing it, changing resource grants or restarting the host.

See [Typed workflows and shared contracts](typed-workflows.md) for catalogue administration, value semantics, migration and editable examples.
