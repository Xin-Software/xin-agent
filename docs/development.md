# Developing Xin Agent

## Run the qualification suite

Install the exact Linux SDK in `global.json` and Python 3.12. From a clean checkout:

```sh
python3 -m venv .venv
. .venv/bin/activate
python -m pip install websocket-client==1.9.0
./scripts/qualify.sh
```

CI runs the same script. It restores locked packages, builds Debug and Release, runs the .NET tests, qualifies Elsa persistence across three processes and exercises Microsoft Agent Framework with an offline provider. It then exercises both service profiles, workflow invocation and authoring, independent module activities and provider sessions, checks formatting and assembles the archives. Set `XIN_TEST_SANDBOX=1` to exercise Bubblewrap on a non-root host supporting unprivileged Linux user namespaces.

Production code lives in `src/`, clients in `clients/`, application tests in `tests/` and independent framework and module probes in `tests/qualification/`. Both release hosts cross-publish for Linux x64 and ARM64. Service tests execute the binary matching the local architecture.

## Release archives

After publishing, run `./scripts/package-release.sh` to assemble core and AI archives for Linux x64 and ARM64. Verify them with `sha256sum -c SHA256SUMS` from the release directory. Each archive includes a self-contained executable under `bin/`, the administrative CLI, configuration examples, the systemd unit and operations documentation.

Build and test the independent web application using the [web client guide](../clients/web/README.md). CI packages it for Linux x64 and ARM64 and exercises the packaged application in Chromium.

## Publish a release

For a PR into `main`, increment the numeric `Version` in `Directory.Build.props`, and add `docs/releases/vX.Y.Z.md`. Automatic qualification runs once when a commit lands on `main`. For pre-merge qualification, select **Framework qualification → Run workflow** in Actions and choose the branch. Manual runs do not publish. After merge, GitHub Actions qualifies the merged commit, verifies the archives and publishes the corresponding GitHub release and tag. The release contains the server and web installers, Linux x64 and ARM64 archives, and a combined checksum manifest. Direct pushes qualify without publishing.

## Execution-record development state

The Context/AI cutover uses Xin SQLite schema 7, with distinct identities for repeated tool approvals within one activity occurrence. Older pre-release execution databases are rejected; retain them for diagnosis and configure a new empty `XIN_STATE` directory. No automatic deletion or migration is performed. See [execution records](execution-records-implementation.md) and [Context/AI implementation](context-ai-implementation.md). Native memory, receipts and resource authority remain separate from optional evidence.

### Native completion delivery

The single-host runtime uses Elsa's distributed bookmark queue worker with no processing throttle. Native bounded wake signals, durable queue storage, workflow/queue locks and periodic recovery remain active. `XIN_BOOKMARK_THROTTLE_MS` accepts 0–500 (default 0) for controlled diagnostics or rollback. It is a processing throttle, not an idle polling interval. See [Context refinement](context-refinement-review.md) for the measurements and limits; do not change durability boundaries to reduce latency.
