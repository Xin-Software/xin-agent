# Developing Xin Agent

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

After publishing, run `./scripts/package-release.sh` to assemble core and AI archives for Linux x64 and ARM64. Verify them with `sha256sum -c SHA256SUMS` from the release directory. Each archive includes a self-contained executable under `bin/`, the administrative CLI, configuration examples, the systemd unit and operations documentation.

Build the independent client with `scripts/package-client.sh` on the target architecture using uv. The script locks the runtime and build dependencies in `clients/uv.lock` and checks the bundled version. Run `tests/client-install.sh` to exercise the native binary, integrity checks, updates and uninstallation. Run `clients/.venv/bin/python tests/client_connections.py CURRENT_BINARY PREVIOUS_BINARY` to qualify the protocol and named-server journeys with isolated server state. CI uses the v0.2.1 source revision for the previous binary and runs separate x64 and ARM64 jobs before publishing a common checksum manifest. A source Python installation is also available with `pip install ./clients`.

## Publish a release

For a PR into `main`, increment the numeric `Version` in `Directory.Build.props`, match the terminal package version in `clients/pyproject.toml`, refresh `clients/uv.lock`, and add `docs/releases/vX.Y.Z.md`. Automatic qualification runs once when a commit lands on `main`. For pre-merge qualification, select **Framework qualification → Run workflow** in Actions and choose the branch. Manual runs do not publish. After merge, GitHub Actions qualifies the merged commit, verifies the archives and publishes the corresponding GitHub release and tag. The release contains the three installers, Linux x64 and ARM64 archives, and a combined checksum manifest. Direct pushes qualify without publishing.
