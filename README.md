# Xin Agent

Build and run workflows that combine conversations, tools and human decisions. Xin Agent runs as a local Linux service. You can close the terminal, return to a session and answer a pending request after a service restart.

## Install the client

Install **xin** on the Linux workstation where you want to chat, author workflows and answer requests. It includes its own runtime. You need a server address and runner access, or a local server installation.

```bash
curl -fsSL https://github.com/Xin-Software/xin-agent/releases/latest/download/install-client.sh | bash
xin
```

Choose **Use local server**, or enter a connection name, your remote server's HTTPS address and the runner token from its administrator. Choose **Connect**. The next launch reopens that connection. Press **F8** to manage or switch servers. [Client guide](docs/client.md)

## Install the server

Install **xin-agent** on the Linux machine that will execute workflows and store sessions. The default installation includes AI support and runs headless. To install both applications on one machine, append `-s -- --with-client` after `bash`.

```bash
curl -fsSL https://github.com/Xin-Software/xin-agent/releases/latest/download/install.sh | bash
```

**Private releases** require an authenticated GitHub CLI with repository access. Choose `install-client.sh` for the workstation or `install.sh` for the server. These commands require a release containing the selected installer.

```bash
installer=$(mktemp)
gh release download --repo Xin-Software/xin-agent --pattern install-client.sh --output "$installer" --clobber && bash "$installer"
rm -f "$installer"
```

Add `~/.local/bin` to PATH if the installer asks. Then run:

```bash
xin-agent setup
xin-agent start
xin-agent status
```

Setup offers the installed provider types. Press Enter to skip AI setup. If you select OpenAI, enter your API key at the hidden prompt. For a local Ollama installation, select `ollama` and accept its local endpoint. You can configure either later using `xin-agent provider add`. On systems without a systemd user manager, keep `xin-agent run` open in another terminal.

## Run your first workflow

1. On a machine with both applications, launch `xin --operator` and connect to the local server. Operator access lets you make the approval decision in this example. For ordinary conversations, launch `xin`.
2. Select **New session**, choose **approve-request**, then **Create session**.
3. Enter a request and send it. When the workflow pauses, choose **approve** and **Reply**. The result appears in the same conversation. Press **F4** to inspect the activity.

## Create a conversational agent

Configure a provider, verify it with `xin-agent provider test NAME`, then restart the service. Open the operator editor and press **F6**. Under **Create or duplicate workflow**, enter a new ID, choose **Conversational agent**, then **Create**. Choose the connection and select or enter a model. Use **Validate** and **Publish**, confirm the revision, then start a session with the new workflow. **Test draft** lets you try it before publication and can incur model or tool costs.

## Reuse a workflow

Choose the **Callable workflow** template. Open **Reusable workflow settings** to define its description, input, output and allowed resources. Publish the revision. In another draft, add **Call workflow** and choose the published workflow, or select it in an Agent block’s tools. The activity shows the pinned contract. [Callable workflow guide](docs/workflow-invocation.md)

![A two-block approval workflow open in the terminal editor](docs/images/workflow-editor.svg)

## Next steps

- Check for releases with `xin-agent update --check`. Install a verified update with `xin-agent update`. [Installation, credentials, backups and migration](docs/administration.md)
- Inspect problems with `xin-agent doctor` and `xin-agent logs`. [Sessions, workflow editing and recovery](docs/operations.md)
- [Release notes](docs/releases/v0.3.0.md) · [API](docs/api.md) · [Architecture](docs/architecture.md) · [Source builds and qualification](docs/development.md)
