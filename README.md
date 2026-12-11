# Xin Agent

Build and run workflows that combine conversations, tools and human decisions. Xin Agent runs as a local Linux service. You can close the web client, return to a session and answer a pending request after a service restart.

## Open the web workspace

Install **Xin Web** on the workstation where you want to design workflows, have conversations and inspect executions. Connect it to a local or remote Xin Agent server. The web client includes its browser assets and runtime in one Linux executable.

```bash
curl -fsSL https://github.com/Xin-Software/xin-agent/releases/latest/download/install-web.sh | bash
xin-web
```

[Web client installation and first use](clients/web/README.md)

## Install the server

Install **xin-agent** on the Linux machine that will execute workflows and store sessions. The default installation includes AI support and runs headless. Install the web client separately if you also use this machine as a workstation.

```bash
curl -fsSL https://github.com/Xin-Software/xin-agent/releases/latest/download/install.sh | bash
```

**Private releases** require an authenticated GitHub CLI with repository access. Choose `install-web.sh` for the workstation or `install.sh` for the server. These commands require a release containing the selected installer.

```bash
installer=$(mktemp)
gh release download --repo Xin-Software/xin-agent --pattern install-web.sh --output "$installer" --clobber && bash "$installer"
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

1. Launch `xin-web`. Choose the discovered local server or enter a remote HTTPS address and runner token.
2. In **Connections**, unlock operator access. In **Workflows**, create a workflow from **Human approval**, save, validate and publish it.
3. Open **Sessions**, select the published workflow and create a session. Submit a request, then answer it in the conversation or **Requests**. Open **Executions** to inspect its result.

## Create a conversational agent

Configure OpenAI or Ollama on the server. Create a **Conversational agent** workflow, select a provider and discover or enter a model. Publish the draft, open a session and send a message. [Provider setup](docs/administration.md) · [Workflow authoring](clients/web/README.md#build-your-first-workflow)

## Add a tool

Register a Python script or existing executable, test it in **Resources**, then select it on an Agent or Invoke Tool block. [Register your first tool](docs/tools.md)

## Reuse a workflow

Create a **Callable workflow**, edit its **Contract**, then publish. In a parent workflow, choose the pinned child revision in a **Call workflow** block or an Agent's tools. [Callable workflow walkthrough](clients/web/README.md#callable-workflows)

![A conditional approval workflow in the web workspace](clients/web/docs/workflow-editor.png)

## Next steps

- Check for releases with `xin-agent update --check`. Install a verified update with `xin-agent update`. [Installation, credentials, backups and migration](docs/administration.md)
- Inspect problems with `xin-agent doctor` and `xin-agent logs`. [Sessions, workflow editing and recovery](docs/operations.md)
- [Release notes](docs/releases/v0.8.1.md) · [API](docs/api.md) · [Architecture](docs/architecture.md) · [Source builds and qualification](docs/development.md)

See [Typed workflows and shared contracts](docs/typed-workflows.md) for catalogue administration, value semantics, development-state reset and editable examples. The [.NET 11 functional workflow report](docs/functional-workflow-report.md) records execution semantics, qualification and limitations.

Development builds require the stable .NET SDK **11.0.101** pinned in `global.json` (C# 15). Install that SDK before running `scripts/qualify.sh`; release packages remain self-contained for Linux x64 and ARM64. Elsa remains pinned to 3.11.0.
