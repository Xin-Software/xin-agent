# Running Xin Agent

This branch uses Elsa Dapper SQLite. On first launch use a new private state directory, as in the example below. The service creates both databases. To recreate baseline workflows, copy their published JSON into the new state directory’s `workflows/` folder or enable the bundled examples. Recreate sessions and runs against this new host. Keep existing EF state intact for use with the EF executable. For an isolated TUI demo, run `XDG_STATE_HOME="$(mktemp -d)" uv run --script clients/xin_tui.py`.

Use the Linux SDK pinned in global.json. Restore and build with the checked-in lock files.

```sh
dotnet restore Xin.Agent.slnx --locked-mode
dotnet publish src/Xin.Agent.Service -c Release -r linux-x64 --self-contained --no-restore
export XIN_STATE="$(mktemp -d)"
export XIN_RUNNER_TOKEN="$(openssl rand -hex 32)"
export XIN_OPERATOR_TOKEN="$(openssl rand -hex 32)"
export XIN_EXAMPLE_WORKFLOWS=1  # Enable the legacy examples used in this walkthrough.
src/Xin.Agent.Service/bin/Release/net10.0/linux-x64/publish/Xin.Agent.Service
```

The service binds to loopback on port 7331. Run it as a dedicated non-root identity. Keep the state directory private and executable/configuration files operator-owned. The application stores prompts, results, checkpoints, interaction responses and workspace files on disk. Protect the filesystem and backups according to their content. Supply bearer tokens through request headers. The two principals own separate runs and sessions. The operator can inspect and resolve either principal's interactions. Restart the host to rotate credentials and disconnect existing clients.

| Setting | Effect |
|---|---|
| XIN_STATE, XIN_PORT | Private local directory and loopback port |
| XIN_RUNNER_TOKEN, XIN_OPERATOR_TOKEN | Two distinct random secrets of 32–256 characters |
| XIN_DEFAULT_WORKFLOW | Optional operator default. A user's saved default takes precedence |
| XIN_WORKFLOWS | Server directory for published native Elsa definitions. Defaults to $XIN_STATE/workflows and is rescanned every second |
| XIN_WORKFLOW_CACHE_ENTRIES | Validated native workflow revisions retained per host. Default 16, range 1–256. Smaller values trade memory for additional SQLite reads and parsing |
| XIN_EXAMPLE_WORKFLOWS | Set to 1 to expose the bundled legacy examples. The offline TUI demo enables them automatically |
| XIN_SKILLS | Protected directory containing one NAME/SKILL.md per registered skill. Startup snapshots the bounded files. API discovery returns metadata |
| XIN_COMMANDS | Opt in to workspace file tools and named Bubblewrap commands with fixed arguments |
| XIN_EXTERNAL_CONTRACT | Enable delegated operations for one configured origin. Use examples/endpoint.json as the contract template |
| XIN_DATABASE_MIB | Application SQLite page limit in MiB, default 512. Reserve additional disk for Elsa, WAL, backups and workspaces |
| XIN_EVENT_TOKEN | Independent source-specific bearer credential for event API submissions |
| XIN_EVENT_SECRET | Independent webhook HMAC key, at least 32 characters |
| OTEL_EXPORTER_OTLP_ENDPOINT | Enable trace and metric export. The SQLite journal works without a collector |
| XIN_EXECUTION_SLOTS, XIN_LIMITS | One to eight active slots (default one) and optional bounded JSON limits, as in examples/limits.json |
| XIN_NETWORK, XIN_NETWORK_TARGETS | Operator network ceiling for commands. Defaults to none. For whitelist, set exact comma-separated IP:port grants |
| XIN_QUALIFIED_MODELS, XIN_REVIEW_MODEL | Explicit comma-separated model identifiers with operator-qualified completion caps and usage reporting, plus optional review alias target |
| XIN_OLLAMA_PORT | Port of the local Ollama server on 127.0.0.1. Defaults to 11434 |
| XIN_PROVIDER | AI executable only. Defaults to the offline fixture. Ollama mode uses a locally installed chat model named by XIN_MODEL. OpenAI mode uses OPENAI_API_KEY and XIN_MODEL |

Both executables default to workstation GC with memory conservation level 5. On the supported .NET 10 runtime, set `DOTNET_GCConserveMemory=0` in the service environment to restore the runtime’s standard conservation setting. `DOTNET_gcServer=1` selects server GC on a multi-core machine. Dynamic profile-guided optimisation defaults to off on both hosts. Set `DOTNET_TieredPGO=1` to enable it for a sustained high-throughput workload. Tiered compilation stays enabled. Restart after changing runtime settings. [Runtime compilation options](https://learn.microsoft.com/en-us/dotnet/core/runtime-config/compilation#profile-guided-optimization). [Memory measurements](performance.md)

For the AI host publish src/Xin.Agent.AI and launch Xin.Agent.AI. Start with the fixture. Live provider calls incur cost and require separate authorization. Never mount credentials or the state directory into command sandboxes.

### Submission and interaction

```sh
curl -sS -H "Authorization: Bearer $XIN_RUNNER_TOKEN" -H 'Content-Type: application/json' \
  -H 'Idempotency-Key: example-1' -d '{"workflow":"confirm","input":{"prompt":"hello"}}' \
  http://127.0.0.1:7331/v1/runs
python3 clients/xin.py interaction/list
python3 clients/xin.py --operator interaction/respond '{"interactionId":"ID","expectedRevision":1,"response":"approve","idempotencyKey":"decision-1"}'
python3 clients/xin.py follow '{"runId":"RUN_ID"}'
```

The Python client requires websocket-client 1.9.0. Use session/start, then pass sessionId on each run/submit. workflow/default with a workflow field persists a principal's preference. An empty object clears it. The agent checkpoint is versioned and tied to its provider and model binding. A session accepts one unfinished run at a time. REST requires an explicit or default workflow. RPC returns the choices if one must be selected.

### Deployment and recovery

The systemd user unit in deploy/ expects the executable under ~/.local/lib/xin-agent and a mode-0600 environment file. Install the executable and configs separately from state. Keep XIN_SKILLS read-only. For editor publication, give the service write access to XIN_WORKFLOWS. The default workflow directory under the private state directory meets this requirement. Deployments enabling XIN_COMMANDS need an unprivileged user namespace and /usr/bin/bwrap plus /usr/bin/prlimit. Test the actual service identity and systemd settings on each target.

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

examples/core.env and examples/fixture.env contain non-secret settings for the two host compositions. Supply fresh credentials separately. XIN_PROFILES points to the profile file. Use the schemas next to the example files when provisioning an installation. Configuration files are read once at startup. Absolute operator paths take precedence over bundled defaults only for their explicitly registered resource category. XIN_EVENT_SOURCE and XIN_PREVIOUS_EVENT_SECRET configure the callback identity and rotation overlap.

The environment schema describes the application's settings as a string-valued object. Combine the selected sample env file with host-specific paths and separately supplied credentials. For an archive installation, copy the contents of its bin directory into the executable directory named by ExecStart. The service manager creates its state directory with mode 0700.

### Terminal interface

Run `uv run --script clients/xin_tui.py` from the checkout or an extracted release. On first launch, choose **Start offline demo** to run the published AI fixture on a free loopback port. The TUI closes its demo process on exit and keeps its sessions under `$XDG_STATE_HOME/xin-agent/tui-fixture` (default `~/.local/state/xin-agent/tui-fixture`). The demo button is available in the AI release and after publishing the AI host locally.

For an existing service, use **Connect**. The form reads XIN_PORT and XIN_RUNNER_TOKEN from the launching shell and accepts a different endpoint and token. Use **New session** to pick a workflow, or select a session and press Enter to inspect its runs. Type a prompt and press Enter to send. The client polls the selected run's durable trace and displays the result. Ctrl+R reloads the session list and Ctrl+Q exits.

Click **Activity** or press **F4** to slide open the right-hand panel. The timeline follows the selected run and shows workflow steps, model calls, tools and approvals with their outcomes. **Show event log** opens the recent raw journal. Press **F4** again or click **Close** to return to the full conversation.

When the selected run requests input, the message field becomes a response selector or an answer field. Choose or type your answer and use **Reply**. The message field returns when the request clears. Confirmation, choice, text and structured answers use the interaction's current revision. Operator-only gates prompt for the service's operator token. In the offline demo, the TUI holds the operator credential and waits for your explicit selection.

### Use OpenAI in the terminal client

The AI host can offer fixture and OpenAI models in the same workflow picker. Credentials belong to the host. For a local host launched by the TUI, export your project API key in the launching shell and choose a Chat Completions model you have qualified for tools, completion caps and usage reporting. The following commands generate a model catalogue from the example using that exact ID. The key stays in the environment.

```sh
# Set OPENAI_API_KEY through your secret manager or shell first.
export XIN_MODEL='YOUR_QUALIFIED_MODEL_ID'
export XIN_QUALIFIED_MODELS="$XIN_MODEL"
config_dir="${XDG_CONFIG_HOME:-$HOME/.config}/xin-agent"
mkdir -p "$config_dir"
export XIN_MODEL_PROFILES="$config_dir/openai-profiles.json"
jq --arg model "$XIN_MODEL" '.[0].model = $model' examples/model-profiles.json > "$XIN_MODEL_PROFILES"
export XIN_PROVIDER=fixture
export XIN_LIMITS="$PWD/examples/chat-limits.json"
uv run --script clients/xin_tui.py
```

To use the bundled workspace-agent in this walkthrough, export `XIN_EXAMPLE_WORKFLOWS=1` before launching the TUI. Choose **Start configured host**, then **New session → workspace-agent → openai / your model (openai-chat)**. The default aliases in this example use the offline provider. Sending a prompt with the OpenAI profile selected uses your API account. Choose **Attach file** to stage a UTF-8 file up to 8 KiB, ask the model to read it, then ask a follow-up in the same session. Closing the client stops its managed host. Relaunch with the same configuration to reopen your sessions. Configured local state lives in `$XDG_STATE_HOME/xin-agent/tui-configured`, separate from the demo. When connecting to a separately managed service, set the same host settings and `XIN_WORKSPACE_TOOLS=read` on that service.

Model profiles pin the provider, model ID, grant list and per-call limits when a session starts. New profiles can be offered on agent, workspace-agent and operator-imported single-agent workflows without a fixed modelAlias. Existing sessions retain their saved binding. Changing a pinned revision requires a new session. A new session with a short user-provided summary also lets you continue after hitting a context or checkpoint limit. Per-call reservations must fit inside the run's cumulative limits. The example chat policy permits eight 16,384-input and 1,024-output reservations in one run. Provider-reported usage is shown separately. The configured host accepts only explicitly qualified live OpenAI models.

The standard workspace-agent can list and read its session directory. Attaching a file is an explicit user action. A name collision with different content is rejected. A trusted imported Xin.Agent node may grant workspaceAccess as a literal String with value read or write and optionally grant a registered commandName. The write grant requires XIN_COMMANDS, which enables the local file policy. Command execution continues to use the configured Bubblewrap policy. Provider streaming is deferred; the TUI shows committed activity and the final response.

Run `uv run --script tests/openai_session_smoke.py` after publishing the native AI host. It drives the TUI and the OpenAI SDK against a local Chat Completions simulator, including a full host restart. Its simulatorPort option is loopback-only and uses a fixed dummy credential. Leave that option out of live profiles.

### Create a workflow in the TUI

Connect to the service and press **F6** (or **Workflows**). A locally launched host supplies its operator credential. For a remote host, unlock management with its operator token. Enter a new workflow ID and choose **Create**. The editor autosaves incomplete drafts on the server. All operator clients share the draft; conflicting saves preserve the local edit and report the conflict. **Reload draft** explicitly replaces the local form with the server version.

A minimal native chat definition is included at `examples/ai-workflows/chat.json`. Copy it to the AI host’s workflow directory to make it available.

For a chat workflow, add **Text input** and enter the opening question. Add **Agent** and give it the incoming value `{{input}}` as its prompt. Appending to a block whose only exit is Finish connects that exit to the new row. Choose **Session model** or a fixed profile and select any permitted tools. **Check** shows validation errors by block. **Try draft** starts an operator test session with a pinned revision and real tool and model permissions. Use **End draft test** to return to runner mode.

For a revision loop, add a Choice after the Agent. Name its exits Accept and Revise. Send Accept to Finish and use the review Agent’s output as its returned value. Send Revise to a Text input, and point that block’s Done exit back to the Agent. Use **Insert input value** to refer to named outputs. A route can carry a value into the target’s `{{input}}`; named outputs bind by stable block ID. Variables use `{{vars.name}}`. A Condition compares two values. A Set variable block sets or adds to a variable. Parallel follows all its named exits. A join with multiple required values names the upstream outputs in its input. A finishing branch can return a value or finish silently.

**Publish** reviews the saved draft against the current published definition, then writes it atomically. New runner sessions can immediately select the workflow. Sessions already open stay pinned across service restarts. **Unpublish** removes the definition from the runner catalog and keeps its draft. **Restore as draft** retrieves a published revision for editing. **Discard draft** leaves the published definition intact. Filesystem edits use the same validation; see the editor catalog for diagnostics. An invalid replacement retains the last valid revision. Duplicate workflow IDs report the conflicting paths.

From the repo root, build the AI host and run the offline authoring checks:

```sh
dotnet build src/Xin.Agent.AI
dotnet publish src/Xin.Agent.AI -c Release -r linux-x64
uv run --script tests/workflow_authoring.py
uv run --script tests/workflow_editor_smoke.py
```

### Use Ollama locally

Start Ollama on the same machine as the Xin AI service. Run `ollama list` and choose an installed chat model. Agent workflows that grant tools need a model supporting tool calls. From the project directory:

```sh
export XIN_PROVIDER=ollama
export XIN_MODEL=qwen3.5:4b
export XIN_LIMITS="$PWD/examples/chat-limits.json"
export XIN_EXAMPLE_WORKFLOWS=1
uv run --script clients/xin_tui.py
```

Choose **Start configured host**, then **New session → agent**. Select the default Ollama profile and ask “Use the service_name tool to tell me the service name.” The **inference** example exercises a single model call. The bundled offline demo uses its fixture provider. Set `XIN_OLLAMA_PORT` if your local server listens on a different port.

For a mixed catalog, a model profile can set `"provider": "ollama"`, the installed model tag, and its permitted workflow IDs. Ollama profiles need no API key or OpenAI qualification setting. Xin sends model calls to Ollama’s local Chat Completions endpoint. [Ollama compatibility documentation](https://docs.ollama.com/api/openai-compatibility)

## Invoke a workflow

Publish a callable contract and select the resulting version on a Call workflow, Agent or Inference block. The [callable workflow guide](workflow-invocation.md) covers grants, input and output contracts, limits, child inspection and cancellation.
