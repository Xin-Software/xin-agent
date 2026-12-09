# Xin Agent

Xin runs native Elsa workflows as a local .NET service. The core executable supports durable REST admission, interactive JSON-RPC over WebSocket, session selection, replay and human gates. The optional AI executable adds raw inference and Microsoft Agent Framework workflows over the same runtime and SQLite ledger.

Start with the [operations guide](docs/operations.md), [API contract](docs/api.md), and [acceptance status](docs/acceptance.md). The [architecture guide](docs/architectural-evolution.md) describes module registration, project boundaries and upgrade qualification. The full release specification remains in [dev-spec.md](dev-spec.md).

## Launch the terminal client

```sh
uv run --script clients/xin_tui.py
```

For local model testing, see the [Ollama setup](docs/operations.md#use-ollama-locally). For an OpenAI model, follow the [OpenAI terminal setup](docs/operations.md#use-openai-in-the-terminal-client). Choose **Connect** for an existing service or **Start offline demo** with the published AI host. Press **F6** to create, test, and publish a server-managed workflow. Select **New session** to run a published workflow. See the [workflow editor guide](docs/operations.md#create-a-workflow-in-the-tui).

## Run the qualification suite

On Linux x64 or ARM64 with a .NET 10 SDK, run:

```sh
./scripts/qualify-frameworks.sh
python3 -m pip install websocket-client==1.9.0
./scripts/test-services.sh
```

The framework script runs the store tests, restores locked dependencies, publishes self-contained binaries for both architectures and exercises the native binaries. It starts the Elsa host three times against the same temporary SQLite directory, then runs a fake-provider Agent and offline OpenAI transport checks. No provider credentials are needed. Package restore requires NuGet access or a populated cache.

## Qualification evidence

| Probe | Verified behavior |
|---|---|
| WorkflowHost | Embedded Elsa 3.11.0 imports and publishes bundled native JSON definitions. The immediate sequence finishes. The event definition suspends with one bookmark. A second host process loads the same instance from SQLite, resumes the saved bookmark and reaches Finished with zero bookmarks. The workflow project has no AI SDK references. |
| Workflow composition | Two instances select different typed prompt references, store them in sequence-scoped variables and suspend at both branches of an Elsa Parallel activity. The second process resumes one branch per instance in opposite orders. The third process completes the joins and reads both original IDs and revisions from workflow output. An unknown alias faults before either gate. |
| Definition pinning | Publishing version 2 of the parallel definition makes new runs finish immediately. Both suspended instances resume on version 1. Use the version ID returned by the importer when pinning a publication because Elsa can assign a new ID. |
| AgentQualification | Microsoft Agent Framework 1.29.0 invokes an approved function exactly once across two fake provider attempts. Raw IChatClient returns the proposed call without executing it. A new agent deserializes the session and receives the matching historical call and result. |
| OpenAI transport | Microsoft.Extensions.AI.OpenAI 11.0.1 sends the maximum completion tokens and reasoning effort to an in-process HTTP fixture. Checks cover input, cached input, output and reasoning usage, one attempt on HTTP 503 with retries disabled, and cancellation during an outstanding request. |

These probes cover parts of A01–A03, A19, A21 and A23. WorkflowHost uses fixed instance IDs in an isolated directory to exercise persistence. It accepts only its bundled definitions. Direct bookmark resume in this probe does not qualify application inbox deduplication or human approval. The fixture cap is a wire-contract check. Actual provider enforcement, live usage and billing require separate qualification.

The parallel probe verifies independently resumable branches and the join. The service tests exercise model fan-out and shared reservations. Set XIN_TEST_SANDBOX=1 when running the service tests on a Linux host with Bubblewrap and unprivileged user namespaces.

The service smoke test additionally exercises the HTTP host, native workflow execution, crash recovery, human authority, JSON-RPC replay, generic delegation and signed events. See the acceptance report for outstanding release criteria.

## Release archives

After publishing, run `./scripts/package-release.sh` to assemble core and AI archives for Linux x64 and ARM64. Verify them with `sha256sum -c SHA256SUMS` from the release directory. Each archive includes a self-contained executable under `bin/`, the Python JSON-RPC client, configuration examples, the systemd unit and operations documentation.
