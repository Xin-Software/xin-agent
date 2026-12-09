# Xin Agent

Xin Agent runs durable, versioned workflows on Linux. A workflow can combine deterministic activities, human decisions, inference, tools and calls to other workflows. Sessions, pending decisions and execution evidence live on the server.

## Install and start

Run as the Linux user that will own the service. The default release includes AI support and runs on x64 and ARM64.

```bash
curl -fsSL https://github.com/Xin-Software/xin-agent/releases/latest/download/install.sh | bash
xin-agent setup
xin-agent start
xin-agent status
```

If prompted, add `~/.local/bin` to PATH. The server listens on `127.0.0.1:7331`. A fresh setup includes an approval workflow you can run without a model or API key. Use `xin-agent run` on systems without a systemd user manager.

For OpenAI, run `xin-agent auth login openai`, enter an API key at the hidden prompt, then run `xin-agent restart`. For Ollama, add a local connection with `xin-agent config edit` and restart. Inspect available models with `xin-agent models list`. Each inference or agent block chooses its connection and model.

## Run and author workflows

With the optional `uv` terminal-client launcher installed, run `xin-agent editor`, choose **Connect**, then **New session**. To publish workflows on your own local installation, run `xin-agent editor --operator` and press **F6**. Remote clients can enter a secure WebSocket URL and their own credentials. The server, installer and administrative CLI are self-contained.

Run `xin-agent update` for a verified update, `xin-agent doctor` for diagnostics and `xin-agent --help` for the command list.

- [Installation, configuration, credentials and migration](docs/administration.md)
- [Workflow authoring, operation and recovery](docs/operations.md)
- [API contract](docs/api.md) and [callable workflows](docs/workflow-invocation.md)
- [Architecture](docs/architecture.md), [developer setup and qualification](docs/development.md), and [performance measurements](docs/performance.md)
