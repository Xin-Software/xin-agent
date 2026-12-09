# Xin Agent

Build and run workflows that combine conversations, tools and human decisions. Xin Agent runs as a local Linux service. You can close the terminal, return to a session and answer a pending request after a service restart.

## Install and start

Install as the user who will run the service. The default package includes AI support and works on Linux x64 and ARM64. While releases are private, download the installer with an authenticated GitHub CLI account that has repository access.

```bash
installer=$(mktemp)
gh release download --repo Xin-Software/xin-agent --pattern install.sh --output "$installer" --clobber && bash "$installer"
rm -f "$installer"
```

The public release installation command is:

```bash
curl -fsSL https://github.com/Xin-Software/xin-agent/releases/latest/download/install.sh | bash
```

Add `~/.local/bin` to PATH if the installer asks. Then run:

```bash
xin-agent setup
xin-agent start
xin-agent status
```

Setup offers the installed provider types. Press Enter to skip AI setup. If you select OpenAI, enter your API key at the hidden prompt. For a local Ollama installation, select `ollama` and accept its local endpoint. You can configure either later using `xin-agent provider add`. On systems without a systemd user manager, keep `xin-agent run` open in another terminal.

## Run your first workflow

1. Launch `xin-agent editor --operator` and choose **Connect**. Operator access lets you make the approval decision in this example. For ordinary conversations, launch `xin-agent editor`.
2. Select **New session**, choose **approve-request**, then **Create session**.
3. Enter a request and send it. When the workflow pauses, choose **approve** and **Reply**. The result appears in the same conversation. Press **F4** to inspect the activity.

The optional terminal client runs through `uv` or a Python environment with the packaged dependency versions. Headless installations need neither. [Terminal client setup](docs/administration.md#terminal-client)

## Create a conversational agent

Configure a provider, verify it with `xin-agent provider test NAME`, then restart the service. Open the operator editor and press **F6**. Under **Create or duplicate workflow**, enter a new ID, choose **Conversational agent**, then **Create**. Choose the connection and select or enter a model. Use **Validate** and **Publish**, confirm the revision, then start a session with the new workflow. **Test draft** lets you try it before publication and can incur model or tool costs.

## Reuse a workflow

Choose the **Callable workflow** template. Open **Reusable workflow settings** to define its description, input, output and allowed resources. Publish the revision. In another draft, add **Call workflow** and choose the published workflow, or select it in an Agent block’s tools. The activity shows the pinned contract. [Callable workflow guide](docs/workflow-invocation.md)

![A two-block approval workflow open in the terminal editor](docs/images/workflow-editor.svg)

## Next steps

- Check for releases with `xin-agent update --check`. Install a verified update with `xin-agent update`. [Installation, credentials, backups and migration](docs/administration.md)
- Inspect problems with `xin-agent doctor` and `xin-agent logs`. [Sessions, workflow editing and recovery](docs/operations.md)
- [Release notes](docs/releases/v0.2.1.md) · [API](docs/api.md) · [Architecture](docs/architecture.md) · [Source builds and qualification](docs/development.md)
