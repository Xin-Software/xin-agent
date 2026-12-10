# Xin Web

Xin Web is the browser workspace for Xin Agent. Install it on the workstation where you want to design workflows, chat with agents and answer human requests. Your execution server can run on a different machine.

## Install and open

On a Linux x64 or ARM64 workstation, install Xin Web from release v0.4.0 or later.

```bash
curl -fsSL https://github.com/Xin-Software/xin-agent/releases/latest/download/install-web.sh | bash
xin-web
```

The executable opens your browser. Use `xin-web --no-browser` to open its private launch link yourself, or `xin-web --port 7333` if another application uses port 7332. Keep the process running while you work. Close it with Ctrl+C. Returning to the listening address works in the browser that opened the launch link. Restart the executable for a fresh private link.

For a private release, download the installer with an authenticated GitHub CLI. You can also select a specific release by passing `--version vX.Y.Z` to the installer.

```bash
installer=$(mktemp)
gh release download --repo Xin-Software/xin-agent --pattern install-web.sh --output "$installer" --clobber && bash "$installer"
rm -f "$installer"
```

Run `xin-web update --check` to check for a release, `xin-web update` to activate it, and relaunch the application. `xin-web uninstall` removes the binaries and retains saved connections. `xin-web uninstall --purge` additionally asks for confirmation before removing its configuration and credentials. Server installations have their own lifecycle.

## Connect to a server

Open **Connections**. Choose **Use local workstation** if an installed local server was discovered. For another server, enter its name, HTTPS address and runner token. **Save and connect** opens the workspace. Advanced deployments can supply a complete WSS endpoint. Remote certificates must chain to a trusted CA.

Use the top bar to switch workspace areas and check the active server and authority. **Appearance** follows your system theme by default. Selecting light or dark saves that preference in this browser. **Open workspace** switches to a saved server and makes it the default on the next launch. **Test** negotiates the protocol without executing a workflow. A verification timestamp records the previous check. It does not establish current availability.

**Unlock operator access** allows authoring and privileged decisions. Remote operator tokens are entered separately and live in process memory. Unlocking a discovered local connection uses the protected local operator credential. Switching servers, locking access or stopping Xin Web clears operator access. Runner and operator sessions belong to their respective principals.

## Create a tool

Resources has a tab for each available resource type. Unlock operator access and open **Resources → Tools → Create a tool**. Name and describe the tool, then write Python directly in the code editor, upload a script or executable, or choose **Installed command** and enter the executable and arguments. Define the input fields and, for Python, the result format. Use **Version, permissions and limits** to configure a timeout, read-only workspace access or mandatory approval. **Create tool** validates and registers it on the connected server.

After the server administrator activates the registration and grants access, use **Prepare tool test** in Resources. Existing packages can also be imported. [Tool tutorial](../../docs/tools.md)

## Build your first workflow

1. Unlock operator access, open **Workflows**, then **Create workflow**. Give it a unique ID and title and choose **Human approval**. This template works without an inference provider.
2. Select a block to edit its prompt or properties. Add activities from the palette. Connect an outcome to a destination by dragging a port or using **Outcome routes → Destination**. The inspector also lets you set route values and resource restrictions. The **Entry** label identifies the starting activity.
3. Choose **Save draft** and **Validate**. Selecting a validation message for a block opens its properties. **Test** creates a session pinned to a saved draft. Sending input can call real providers or tools.
4. Choose **Publish** and confirm. Published revisions are immutable. Existing executions retain their pins. **History** lets you inspect and restore an older projection as a draft.

Use **Variables** in the workflow toolbar to see existing assignments or add a named value. For example, add `topic` with the value `deployment`, connect the new **Set topic** block before an Agent, and choose `{{vars.topic}}` under **Insert binding** in its prompt. For a numeric counter, open **Variables → counter → Add increment block** and connect the block on the route where the counter should advance. **Amount to add** defaults to `1`. **Run** scope is the default. A run-scoped value must be assigned before it is read. For a counter that persists between messages, set the increment block’s **Scope** to **Session**, use **Add to current value** with amount `1`, and select `{{vars.session.counter}}` in downstream blocks. An unset session variable reads as empty text and its first increment starts from zero. A **Set value** block overwrites the counter every time it runs, so a counter starting at zero needs only the increment block. A successful turn commits the new value. A suspended turn retains its staged value across restart, and a cancelled or failed turn leaves the previous committed value intact. Each session is independent. Standalone and child executions get private values lasting only for that execution.

To invoke a registered tool directly, add **Tool Call**, choose a tool and fill its typed input fields. Choose **Bind** next to a field to use an incoming value, a block output or a variable. **Input source → Workflow value** accepts a binding for the whole argument object. Connect the **Done** route to the next activity or to **Finish**.

To send several values to one activity, add **Coalesce** from the palette. Under **Combined output**, use **Insert binding** to select named block outputs or workflow variables. For example, combine a message and counter on separate lines, then connect **done** to an Agent that uses `{{input}}`. The result is one text value in template order. Select values available on every execution path that reaches the block. For parallel branches, route both branches to Coalesce before continuing.

Node positions are saved in this browser for this server and workflow. Moving a node changes its layout. Route connections determine execution order. If another editor has saved a newer revision, the server rejects the stale save and your edits stay in the open tab. Compare with the current draft in a second tab before closing it.

![Graphical editor showing a validated request, condition and approval workflow](docs/workflow-editor.png)

### Sessions and inference

Choose **Conversational agent** when creating a workflow. Select a provider connection and discover or enter a model. The operator configures the connection on the execution server. In the Agent block you can configure its prompt, conversation history, tools, skills, output fields and inference limits. Provider, model and reasoning fields accept supported workflow bindings. Unknown model capabilities remain labelled unknown. Other templates include **Blank**, **Single inference** and **Independent review**.

In **Sessions**, select the published workflow, create a session and send a message. Open **Session settings** to rename, archive or attach a supported text file to a workspace-enabled session. Reopen the same server and authority to resume the conversation.

### Callable workflows

Start with **Callable workflow** and open **Contract**. Set the description, input and output types, nested fields and permitted resources. Publish the workflow, then open a parent draft and add **Call workflow**. Select the published child revision under **Tools and callable revisions**. The inspector shows its contract and grants. You can select the same published capability in an Agent block's tool list. Resource restrictions and authorization are enforced on the server.

### Watch and respond

**Executions** shows run state, pinned revision, block visits, results, usage including child runs, and links to child executions. Select a visited node to inspect its occurrences. The journal provides sequence numbers, timestamps and event details. The graph reads journal pages from its last observed sequence to highlight traversed routes. Use **Next page** to inspect later events in long executions.

Expand an **Activity visit** to see the values used on that visit, including expanded bindings, comparison operands and its output. Under **Model calls**, select **View prompt** to inspect the ordered instructions, messages, tool calls, results and tool definitions passed to the provider adapter for that attempt. Known credentials are redacted. Calls made before prompt recording was available have no historical snapshot. These records retain conversation and tool content in the server database and its backups.

Use **Requests** for the current authority's pending interactions. An execution also shows its own requests and those of its descendants. Confirmations, choices and answers use the server-supplied revision. An operator-only decision requires an explicit unlock. A lost event stream reconnects from its cursor. Reconnection does not resubmit a prompt or a decision.

![Pinned execution topology and recorded activity visits](docs/execution.png)

## Configuration and security

Xin Web uses `$XDG_CONFIG_HOME/xin-web` (default `~/.config/xin-web`). Its TOML configuration contains the selected connection, display names, endpoints, credential references and the application preferences:

```toml
schema_version = 1

[application]
port = 7332
open_browser = true
```

Use the connection form to maintain named profiles. The credential store is **plaintext protected by filesystem permissions**. The private directory requires mode 0700. Files require mode 0600 and a single link, owned by the current user. Writes use atomic replacement. One process holds the profile directory lock. Protect your account and its backups. Browser-side storage holds canvas coordinates. Runner tokens stay in the Go backend after entry. Provider secrets remain on the execution server.

The local browser and other programs running under the same workstation account are trusted. The HTTP listener binds to IPv4 loopback and validates Host, Origin, a private launch session and mutation CSRF tokens. Use the browser locally. Exposing this listener through a public reverse proxy or a shared host requires a separate security design. Serve the **execution server** over TLS when connecting remotely.

Xin Web negotiates Xin protocol 1 and requires sessions, execution replay and tracing. Workflow editing requires the authoring capability and operator access. Servers from v0.3.0 provide the journal and activity visits. The pinned graph additionally requires the advertised `execution-topology` capability. Native workflows that have no authoring projection remain inspectable through their journal.

## Independent build and qualification

From this directory:

```bash
go mod verify
go test ./...
go build -trimpath -o xin-web .
./xin-web --no-browser
```

The Go module builds without the server source, a .NET SDK, Python or Node. Its binary embeds all templates and browser assets. Go module versions and hashes are recorded in `go.mod` and `go.sum`. Vendored browser dependencies are HTMX 2.0.11, Bulma 1.0.4 and Drawflow 0.0.60. Their notices are in `static/vendor`. The release packager includes notices for the Go runtime and linked modules.

`release/package.sh VERSION ABSOLUTE_OUTPUT_DIR` builds a standalone Linux archive and installer. Run `tests/install.sh ABSOLUTE_OUTPUT_DIR VERSION` for a temporary installation, recovery and update test. `node --test tests/graph.test.mjs` checks the document adapter. Browser qualification takes independent executables:

```bash
go build -o /tmp/xin-web-gateway ./tests/tlsgateway
uv run --with playwright==1.59.0 playwright install chromium
uv run --script tests/browser.py ./xin-web /path/to/Xin.Agent.AI --tls-gateway /tmp/xin-web-gateway
```

A native browser installation can be selected with `--chromium /path/to/chrome`. The browser test creates disposable state, uses a local inference fixture, and stops only the processes it starts. Run with the module qualification host and `--module` to check third-party activity controls. Browser tooling and the test TLS gateway are development dependencies.

[Engineering and qualification report](docs/qualification.md)
