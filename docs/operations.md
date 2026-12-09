# Operating workflows

Install and configure the service using the [administration guide](administration.md).

### Submission and interaction

```sh
curl -sS -H "Authorization: Bearer $XIN_RUNNER_TOKEN" -H 'Content-Type: application/json' \
  -H 'Idempotency-Key: example-1' -d '{"workflow":"confirm","input":{"prompt":"hello"}}' \
  http://127.0.0.1:7331/v1/runs
python3 clients/xin.py interaction/list
python3 clients/xin.py --operator interaction/respond '{"interactionId":"ID","expectedRevision":1,"response":"approve","idempotencyKey":"decision-1"}'
python3 clients/xin.py follow '{"runId":"RUN_ID"}'
```

The low-level Python examples above use the source checkout and websocket-client 1.9.0. The installed client provides these interactions through `xin`. Use session/start, then pass sessionId on each run/submit. workflow/default with a workflow field persists a principal's preference. An empty object clears it. The agent checkpoint is versioned and tied to its provider and model binding. A session accepts one unfinished run at a time. REST requires an explicit or default workflow. RPC returns the choices if one must be selected.

### Deployment and recovery

Run command-enabled deployments as a non-root user with unprivileged user namespaces, Bubblewrap and prlimit available.

For a consistent backup, stop the service and wait for exit, copy the entire state directory including SQLite sidecar files and workspaces, plus XIN_WORKFLOWS if it points outside that directory, then restart. Restore into a separate private directory with the matching binaries, config and module selection. Check /health/ready, run status, pending interactions and trace before switching over. Backups contain secrets if users place secrets in prompt or file content. Retain admissions and receipts with their workflows. An isolated restore can require different endpoints to prevent new external calls.

| Boundary | Recovery behavior |
|---|---|
| Crash after admission | A stable run ID links the queued intent to its Elsa instance. Matching idempotent retries return the same run |
| Confirmation wait | Reconcile suspended instances against their pinned Elsa bookmarks at startup. Commit decision and resume intent in one application transaction |
| Missing or mismatched bookmark | Quarantine the run as uncertain and invalidate pending interaction |
| Live tool wait | Interrupt on restart. A recorded decision is bound to the exact operation and consumed once within the original invocation |
| Lost external create response | Retry once with the same key only for an explicitly configured idempotent endpoint. Otherwise preserve uncertainty. Poll authoritative status and result before completing |
| External cancellation | A local cancellation leaves the remote outcome uncertain. Use the configured external/cancel operation to request upstream cancellation and poll for confirmation |
| Interrupted provider or tool attempt | Preserve attempt history and reservations. Avoid resubmission of uncertain effects. Query run status, trace and usage before manual investigation |

Full-lifecycle runs retain their identity while suspended. A hosted request does not detach another untracked execution. Use an HTTPS gateway with access controls for a remote deployment. The local server is designed for a single writer with local SQLite.


### Sandbox network grants

Operator-defined commands have a fixed executable, arguments and a network grant. The input is bounded standard input. A workflow can set a literal commandName on Xin.Agent to expose only that command through MAF. The local workflow exposes the configured command catalogue to its authenticated runner. Shell executables can only be selected in operator configuration.

The none and whitelist modes run in a fresh network namespace. A whitelist target has name, numeric address and port fields. Each named socket under /run/xin-egress leads only to its configured IP and port. Tools must support a Unix-socket transport, for example curl with --unix-socket. This avoids DNS-based changes of destination. Up to eight connections can be opened per invocation, with 64 KiB per direction and a command deadline. The yes mode requires an explicit host ceiling of yes and shares the host network namespace. An invalid or excessive per-command grant prevents startup.

Workspace files are isolated by session or run. Commands see that workspace read-only, a bounded temporary filesystem and the distribution's /usr tree. Only the dedicated file operations persist changes. Keep secrets out of system binaries and the tool image. Use chmod and OS-level protection for configuration and skill directories. The grant digest, model revisions, skill revisions and endpoint contract revision contribute to the run policy snapshot. Incompatible policy changes quarantine pending runs. A new session is needed for incompatible MAF checkpoint bindings.

The operator's input, completion, call, activity, tool and total-age limits participate in the pinned policy revision. The provider reserves its qualified input ceiling and completion allowance for every call. The API reports cached input and reasoning tokens as subsets of the provider totals. Missing usage leaves the attempt unsettled.

### Terminal interface

Run `xin` and choose **Connect**. For remote access enter the server’s hostname and runner credential. Open a session or choose **New session**. Ctrl+R refreshes the list. F2 names or archives the current session. Ctrl+A switches to the archive, where F2 can restore a session. Archiving keeps its journal and checkpoints.

Click **Activity** or press **F4** to slide open the right-hand panel. The timeline follows the selected run and shows workflow steps, model calls, tools and approvals with their outcomes. **Child executions and usage** opens the expandable execution tree. Each node separates direct model calls from calls including descendants. **Show event log** shows recent events. **Full journal** pages through the evidence from the first event, including payloads and timestamps. Press **F4** again or click **Close** to return to the full conversation.

When the selected run requests input, the message field becomes a response selector or an answer field. Choose or type your answer and use **Reply**. The message field returns when the request clears. Confirmation, choice, text and structured answers use the interaction's current revision. Operator-only gates prompt for the service's operator token. In the offline demo, the TUI holds the operator credential and waits for your explicit selection.

### Create a workflow in the TUI

Connect to the service and press **F6** (or **Workflows**). Launch with `xin --operator workflows` to administer the local installation. For a remote host, unlock management with its operator token. Expand **Create or duplicate workflow**, enter an ID, select a template and choose **Create**. The editor autosaves incomplete drafts on the server. All operator clients share the draft; conflicting saves preserve the local edit and report the conflict. **Reload draft** explicitly replaces the local form with the server version.

The shipped approval workflow runs without a provider.

For a chat workflow, add **Text input** and enter the opening question. Add **Agent** and give it the incoming value `{{input}}` as its prompt. Appending to a block whose only exit is Finish connects that exit to the new row. Select a provider connection, discover or enter a model ID, and select any permitted tools. **Validate** shows validation errors by block. **Test draft** starts an operator test session with a pinned revision and real tool and model permissions. Use **End draft test** to return to runner mode.

For a revision loop, add a Choice after the Agent. Name its exits Accept and Revise. Send Accept to Finish and use the review Agent’s output as its returned value. Send Revise to a Text input, and point that block’s Done exit back to the Agent. Use **Insert input value** to refer to named outputs. A route can carry a value into the target’s `{{input}}`; named outputs bind by stable block ID. Variables use `{{vars.name}}`. A Condition compares two values. A Set variable block sets or adds to a variable. Parallel follows all its named exits. A join with multiple required values names the upstream outputs in its input. A finishing branch can return a value or finish silently.

**Publish** reviews the saved draft against the current published definition, then writes it atomically. New runner sessions can immediately select the workflow. Sessions already open stay pinned across service restarts. **Unpublish** removes the definition from the runner catalog and keeps its draft. **Restore draft** retrieves a published revision for editing. **Discard draft** leaves the published definition intact. Filesystem edits use the same validation; see the editor catalog for diagnostics. An invalid replacement retains the last valid revision. Duplicate workflow IDs report the conflicting paths.

## Invoke a workflow

Publish a callable contract and select the resulting version on a Call workflow, Agent or Inference block. The [callable workflow guide](workflow-invocation.md) covers grants, input and output contracts, limits, child inspection and cancellation.
