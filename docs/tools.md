# Use a tool in a workflow

Use a tool when a workflow or an Agent needs to perform an operation. Use a skill for instructions about when and how to perform it. Selecting a skill does not grant access to a tool. The same tool can serve deterministic workflows and model-driven activities.

## Create a Python tool in the browser

1. Unlock operator access and open **Resources → Create a tool**.
2. Enter `uppercase` as the tool name and describe it as “Convert text to uppercase.” Keep **Python script**, the default `text` input and the `result` output.
3. In the code editor, change `request["text"]` on the last line to `request["text"].upper()`. Select **Create tool**.
4. Once the server has restarted with the appropriate tool grant, open **Prepare tool test**, enter `hello` and submit. The result field should contain `HELLO`.

To wrap an existing executable, choose **Installed command**. For example, enter `wc`, add `-w` as an argument and choose `text` for standard input. Command results include the exit status and captured output. Tool creation and registration require no local package files.

## Import or register a packaged Python tool

Create a directory with two files. Save this as `calculate.py`.

```python
import json
import statistics
import sys

values = json.load(sys.stdin)["values"]
json.dump({"mean": statistics.mean(values), "median": statistics.median(values)}, sys.stdout)
```

Save the following as `tool.toml` in that directory.

```toml
schema_version = 1

[tool]
name = "calculate_statistics"
version = "1.0.0"
description = "Return the mean and median of a nonempty list of numbers."
category = "analysis"

[execution]
protocol = "json-stdio"
executable = "python3"
script = "calculate.py"
arguments = ["-I", "calculate.py"]
timeout_seconds = 8

[permissions]
workspace = "none"
network = "none"

[input]
type = "object"
properties = { values = { type = "array", items = { type = "number" } } }

[output]
type = "object"
properties = { mean = "number", median = "number" }
```

In Xin Web, unlock operator access in **Connections** and open **Resources → Import an existing tool package**. Select `tool.toml` and the implementation file it declares, then choose **Register tool**. For a system executable with fixed arguments, just select the manifest. Files come from your workstation and are validated on the selected server. Registration does not run the package. The web form accepts new tools and identical revisions. Replacing an existing revision requires the server CLI.

Alternatively, as the server installation account, validate and register the directory: Install any required interpreter through your normal system administration process. The server needs Bubblewrap, util-linux prlimit and a non-root account with working Linux user namespaces.

```bash
xin-agent tools validate ./calculate-statistics
xin-agent tools register ./calculate-statistics
xin-agent tools show calculate_statistics
```

Add `tool/calculate_statistics` to the appropriate existing `[access]` grant lists in `config.toml`. Preserve the other entries. Grant it to the operator for testing and to each runner that should execute it. Drain active and suspended work before restarting the service to load the registration and grants. A changed resource policy can invalidate an earlier execution binding.

```bash
xin-agent restart
printf '%s\n' '{"values":[2,3,10]}' | xin-agent tools test calculate_statistics --stdin
```

In the web client, open **Resources** with operator access. Find the tool and select **Prepare tool test**. Enter three values and submit. The test runs a real workflow under your authority. Expect a mean of 5 and median of 3. Open the associated execution to inspect the result and resource revision.

![Testing a registered calculation tool in the web client](../clients/web/docs/registered-tool.png)

In **Workflows**, choose **Tool Call** from the activity palette, select the calculation tool, and fill the input fields. Use **Bind** beside a field to select an incoming value, block result or variable. To supply the entire input object at once, change **Input source** to **Workflow value**. A subsequent block can use `{{calculate.mean}}` if the Tool Call block ID is `calculate`. For model-driven use, select the same tool on an ordinary Agent block and choose a provider/model that supports function calls. Select a published callable workflow by its versioned binding when the operation itself needs a durable workflow or human interaction.

## Package and process contract

- TOML schema version 1 accepts the illustrated tables. The tool name starts with a lowercase letter and contains at most 48 lowercase letters, digits or underscores. Category defaults to `general`. A package contains a manifest (up to 16 KiB) and optionally one named implementation file (up to 64 KiB). Registration validates the package without starting a process.
- Tools use the callable workflow contract types `string`, `number`, `boolean`, `array` and `object`. All declared object fields are required. Extra or duplicate fields fail validation. Arrays hold at most 64 items. External schema URLs and arbitrary JSON Schema keywords are unsupported.
- A fresh process receives one UTF-8 request and returns one UTF-8 response. JSON tools must exit zero and print exactly one JSON value matching `output` on stdout. Put diagnostics on stderr. JSON tool stderr is retained as an execution artefact when available. Input and JSON response limits are 8 KiB. Invalid JSON, schema errors and nonzero JSON tool exits fail the invocation.
- Use `protocol = "command"` for a program such as `wc`. Set `arguments = ["-w"]` and `stdin_field = "text"` to pass one declared input field to stdin. Omit the output table. Each fixed argument is passed separately. Use a whole argument such as `"$filename"` after a literal `"--"` only with programs that honour that end-of-options marker. Model inputs cannot choose an executable.
- Command results include exitCode, stdout, stderr, durationMs, truncated and an optional artifact ID. A nonzero program exit is a result. A timeout, sandbox setup failure or stream exceeding 32 KiB fails the invocation. Command output above 1,024 characters gets bounded previews and an execution-owned artefact. The web client displays paged contents under **Executions**. Use `tool/store_artifact` to retain an explicit text result. Grant and select `tool/read_artifact` to let a model read its own execution's output in 512-character sections.
- The host grants an isolated process a read-only system runtime, no network, a cleared environment and bounded temporary storage. Use a program from /usr/bin or set executable to ./filename to package a small executable directly. Package registration copies the implementation. Manifest bytes, packaged file contents and the SHA-256 of the selected system executable determine the revision. A changed executable requires explicit replacement. Shared libraries and transitive interpreter dependencies remain operator-managed. Document and pin them separately when reproducibility matters.
- `xin-agent tools list` lists active registrations. Re-registering identical content is idempotent. Use `register PATH --replace` to select changed content and `retire NAME` to deactivate. Restart to apply. Retired snapshots remain available to the operator. A changed admission policy can prevent resuming a suspended execution. Drain affected executions before switching revisions. New executions use the active package at admission.

## Managed workspaces

Run `xin-agent workspace create lab` and populate the printed directory with the files you intend to share. Treat it as service-managed while workflows run. External writers or moving directories concurrently are unsupported. Keep host credentials and unrelated files outside the managed root. Linux kernels must support openat2 and statx. Symlinks, crossing mounts and reading multiply linked files are rejected.

Grant `workspace/lab` for reading and additionally `workspace-write/lab` for modifications. Grant the individual tools, such as `tool/workspace_list`, `tool/workspace_read`, `tool/workspace_search`, `tool/workspace_create` and `tool/workspace_patch`. Select **lab** when starting a session. The selection persists between interactions. A child needs its own narrowed workspace and tool grants. Attachment tools continue to use their session attachment area.

Listing returns up to 64 entries per directory. Reading selects up to 64 lines and returns numbered text and plain content. Search is bounded to 512 tree entries and a 4 MiB scan. Patch requires a unique expected string in a file up to 8 KiB. Create refuses an existing target. A package with `permissions.workspace = "read"` receives a private read-only workspace snapshot. Use the governed filesystem tools for changes.

Configure per-process ceilings in `[modules.local_tools]` with `memory_mib` (default 256), `cpu_seconds` (5), `processes` (64) and `temporary_mib` (4). The manifest deadline is 1–30 seconds. These are Linux resource and namespace limits. They do not provide aggregate cgroup accounting for all descendants. A deployment's existing named-command egress policy remains separate. Registered package protocols currently support only isolated networking.

## Run a program with workflow-supplied arguments

For ordinary executables, a fixed package such as the word-count example is sufficient. To accept a structured argument list, an operator can enable `allowArguments` for a named command in the catalogue configured by `modules.local_tools.commands`.

```json
[{"name":"count","executable":"/usr/bin/wc","arguments":[],"network":"none","allowArguments":true}]
```

Grant `tool/run_process`, `process/count` and the relevant workspace separately. Select **run_process** on the block. Supply `executable` as the registered name, `arguments` as a list, `workingDirectory` relative to the selected workspace, `stdin` as text and `timeoutSeconds` between 1 and 30. The configured prefix precedes the supplied arguments. Each program receives a read-only workspace snapshot. Granting an interpreter or build tool can enable arbitrary code inside that sandbox. This mode requires network isolation.

## Approval, budgets and retention

Set `approval = true` under permissions for operations requiring operator approval. Use Tool Call directly, or expose an ordinary callable workflow containing Tool Call to an Agent. The workflow suspends at the proposed operation. An operator approves once or rejects. A direct function call without a matching approved proposal fails closed. Approval is bound to the execution, block visit, arguments, tool revision and workspace. A host crash with an unresolved side-effect intent can produce an uncertain outcome.

For a named provider with streaming support, enable **Show live response** in the block's inference settings. Sessions displays provisional assistant text as it arrives and retains the final workflow reply. Process previews show bounded complete lines during longer command runs. A disconnected client can miss previews but fetches the authoritative execution record and final outcome after reconnecting. Previews are not used for correctness or retry. The guard reserves once per provider attempt and marks interrupted or unreported usage uncertain.

Existing execution tree limits apply. An operator may enable `limits.reuse_settled_reservations` to reuse capacity after a provider reports usage. Outstanding or uncertain usage remains conservatively charged. Named-provider Agent blocks with history and an explicit serialized context ceiling can omit whole intermediate turns; inspect context.compacted in execution evidence. The guard retains the initial and latest user turns. The serialized ceiling can be set up to 65,536 bytes. Above the historical 16,128-byte range the host increases its conservative per-attempt input reservation. Configure sufficient cumulative token allowance before selecting a larger ceiling. Serialized bytes and provider token counts are distinct.

Artefact quotas are 512 KiB per root execution and 4 MiB across the service. Artefacts expire after 24 hours; expired rows are reclaimed on subsequent writes. Output may contain sensitive workspace content and is visible to the execution's authorised reader. Credential redaction covers known server secrets and is not a general data-classification system.

## Examples and qualification

The examples directory includes ready-to-register calculation, word count, Git status and fixture verification packages. The example workflow JSON files are editor design documents for workflow/manage/save, check and publish. Select a locally available provider and model in the workspace assistant. Install the ordinary development skill in the configured skills directory and grant it independently. Use a copy of the fixture for tests.

- [Tool packages](../examples/tools)
- [Workflow designs, skill and disposable fixture](../examples/tool-platform)
- [Public protocol](api.md)

For a bounded independent review, publish the independent-review design first. In reviewed-workspace, select its published revision in the Call workflow block before validation. The reviewer receives the implementation report and test evidence and only its provider grant. The parent checks the review and process exit code and permits two implementation attempts.
