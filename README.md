# Xin Agent

Xin runs native Elsa workflows as a local .NET service. The core executable supports durable REST admission, interactive JSON-RPC over WebSocket, session selection, replay and human gates. The optional AI executable adds raw inference and Microsoft Agent Framework workflows over the same runtime and SQLite ledger.

Start with the [operations guide](docs/operations.md), [API contract](docs/api.md), and [acceptance status](docs/acceptance.md). The [architecture guide](docs/architecture.md) describes module registration, project boundaries and upgrade qualification. The original proposal and acceptance criteria are in [dev-spec.md](dev-spec.md).

## Launch the terminal client

```sh
uv run --script clients/xin_tui.py
```

For local model testing, see the [Ollama setup](docs/operations.md#use-ollama-locally). For an OpenAI model, follow the [OpenAI terminal setup](docs/operations.md#use-openai-in-the-terminal-client). Choose **Connect** for an existing service or **Start offline demo** with the published AI host. Press **F6** to create, test, and publish a server-managed workflow. Select **New session** to run a published workflow. See the [workflow editor guide](docs/operations.md#create-a-workflow-in-the-tui).

## Run the qualification suite

Install the exact Linux SDK in `global.json` and Python 3.12. From a clean checkout:

```sh
python3 -m venv .venv
. .venv/bin/activate
python -m pip install websocket-client==1.9.0 textual==8.2.8
./scripts/qualify.sh
```

CI runs the same script. It restores locked packages, builds Debug and Release, runs the .NET tests, qualifies Elsa persistence across three processes and exercises Microsoft Agent Framework with an offline provider. It then exercises both service profiles, workflow invocation and authoring, the independent module and terminal clients, checks formatting and assembles the archives. Set `XIN_TEST_SANDBOX=1` to exercise Bubblewrap on a non-root host supporting unprivileged Linux user namespaces.

Production code lives in `src/`, clients in `clients/`, application tests in `tests/` and independent framework and module probes in `tests/qualification/`. Both release hosts cross-publish for Linux x64 and ARM64. Service tests execute the binary matching the local architecture.

## Release archives

After publishing, run `./scripts/package-release.sh` to assemble core and AI archives for Linux x64 and ARM64. Verify them with `sha256sum -c SHA256SUMS` from the release directory. Each archive includes a self-contained executable under `bin/`, the Python JSON-RPC client, configuration examples, the systemd unit and operations documentation.
