# Administering a Linux installation

## Installation and lifecycle

The release installer requires Bash, curl, GNU tar, coreutils and flock. It defaults to the AI-enabled profile. Pass options to the installer through Bash, for example:

```bash
curl -fsSL https://github.com/Xin-Software/xin-agent/releases/latest/download/install.sh | bash -s -- --version v0.2.0 --profile core
```

For access-controlled releases, the same installer also works with an authenticated GitHub CLI:

```bash
installer=$(mktemp)
gh release download --repo Xin-Software/xin-agent --pattern install.sh --output "$installer" --clobber && bash "$installer"
rm -f "$installer"
```

Use `xin-agent update --check` to compare versions without installing. The installer checks the release checksum, rejects unsafe archive members and starts the candidate in temporary isolated state to verify readiness. It checks the active configuration and existing database pair for SQLite integrity and known schema incompatibilities before switching the `current` symlink. This preflight does not rehearse every suspended execution. A successful update retains the previous release and prunes earlier managed versions. Updates preserve the profile and restart a previously running systemd service. A failure after activation leaves the previous binaries available. Inspect `xin-agent logs`, fix the cause and repeat the update. Restore databases and binaries together if recovery requires an older version. Running an older binary against a newly migrated database requires a separate compatibility decision.

`setup --non-interactive` initialises a private configuration and generates distinct local runner and operator credentials. Repeat setup to repair missing first-run files. The service registration is installed when the user's systemd manager is available. Use `start`, `stop`, `restart`, `status`, `logs --follow` and `doctor` for operation. Use `xin-agent enable` for automatic startup at login and `xin-agent disable` to turn it off. Start and restart wait for the managed process to answer the readiness probe. Use `run [--port PORT]` for foreground or container operation. `version` reports the active version and profile. `uninstall` removes managed binaries and service registration. Only `uninstall --purge` with the typed confirmation deletes default configuration, credentials and data. Custom data directories require manual removal.

| Location | Contents |
|---|---|
| `$XDG_CONFIG_HOME/xin-agent` | config.toml, auth.json, local runner.token |
| `$XDG_DATA_HOME/xin-agent` | xin.db, elsa.db, workflows, skills, workspaces |
| `$XDG_STATE_HOME/xin-agent` | installation.json and interrupted activation marker |
| `~/.local/lib/xin-agent/versions` | Immutable releases selected via current |
| `~/.local/bin/xin-agent` | Stable administrative entry point |

Unset XDG variables default to `~/.config`, `~/.local/share` and `~/.local/state`. Set `XIN_INSTALL_ROOT` and `XIN_BIN_DIR` to change binary locations. Use the same overrides for future installations or removal. `XIN_STATE` overrides the data directory. Model discovery uses a disposable in-process cache.

## Terminal client

Run `xin-agent editor` to connect using the local runner credential. Use `xin-agent editor --operator` to unlock local workflow management and operator-only decisions. For a remote service, enter its WSS endpoint and runner credential. F6 prompts separately for operator access. The client can use [uv](https://docs.astral.sh/uv/getting-started/installation/) to resolve its pinned dependencies. Alternatively, activate a Python 3.10+ environment containing `textual==8.2.8` and `websocket-client==1.9.0`. Installing and running the service requires neither option.

## Server configuration

First-run TOML contains only `schema_version = 1`. Edit using `xin-agent config edit` (set `EDITOR` to an executable path); validate with `xin-agent config validate`. `config show` lists persistent fields. Use `config path` to locate the file, `config reference` to list registered settings, `config show --effective` for resolved operational fields, or `config get server.port` for a single field. For example, `xin-agent config set server.port 7332` validates and saves a port change. If a config edit fails, the CLI prints the private draft filename. Use `xin-agent config edit --resume .edit-…toml` to reopen it. Restart after edits or credential rotation. Unknown fields and unsupported schema versions fail validation. Defaults apply first, followed by TOML, supported environment overrides and the foreground port argument. The direct host executable remains available to legacy embedded deployments.

| Section | Supported fields and defaults |
|---|---|
| server | host (127.0.0.1), port (7331) |
| execution | slots (1, maximum 8) |
| storage | database_limit_mib (512, application ledger) |
| workflows | default, callables (optional callable-contract file), cache_entries (16) |
| limits | max_calls (4), max_input_tokens (65536), max_output_tokens (1024), max_activities (128), max_tool_calls (8), max_workflow_age_seconds (3600), provider_timeout_seconds (30) |
| invocation | max_depth (4), max_children (32), max_outstanding (8), max_batch (8) |
| access | runner_grants, operator_grants. Each optional array contains exact resource keys such as `provider/local`. Omission retains the dedicated principal's unrestricted resource catalogue. An empty array grants no resources. |
| logging | level (warning, information or error) |
| telemetry | endpoint (optional OTLP receiver) |
| events | source, signing_credential, previous_signing_credential, token_credential |
| modules.local_tools | enabled, workspace ("read"), commands (command-definition file), network ("none", "whitelist" or "yes"), network_targets (comma-separated IP:port entries) |
| modules.delegation | enabled, contract (external service contract file), credential |
| providers.NAME | type, base_url, credential (API key reference for OpenAI) |
| updates | channel ("stable") |

File-based contracts and skills remain independently managed. Use absolute paths for external files. `auth set REF` stores a module or event secret before referencing it in TOML. Modules can describe their settings through `IConfigurableModule`; the host validates and projects them into the module's injected .NET configuration. The two installed modules are inert until configured. Setting `enabled = false` disables their registration.

## Connections and activities

```toml
schema_version = 1

[providers.local]
type = "ollama"
base_url = "http://127.0.0.1:11434"

[providers.business]
type = "openai"
credential = "work-key"
```

Create connections interactively with `xin-agent provider add`. Equivalent unattended commands include `xin-agent provider add local ollama` and `xin-agent provider add business openai`. Use `provider edit NAME` to change a connection, `provider list` to inspect it, and `provider remove NAME --yes` to remove the connection while retaining its credential. Use `xin-agent auth login business`. For automation, pipe secret input from your secret manager to `xin-agent auth login business --stdin`. `auth login openai` can initialise the standard OpenAI connection. `auth list` and `auth status` show whether a credential is configured. `auth logout NAME` removes its referenced credential, and reports all affected connections. Shared references require confirmation or `--yes`. Restart before relying on a credential change.

Configure an HTTPS API base or a loopback HTTP endpoint. A root URL uses the provider's OpenAI-compatible `/v1/` API. Discovery uses the models endpoint without paid inference. Use `models list` or `models refresh --provider NAME` with the service running. Results report availability or authentication failures independently per connection. They are bounded to 256 entries per connection and expire after ten minutes. Providers often omit per-model capabilities. The server accepts manual model IDs and records actual usage, reserving a conservative 16384 input tokens per request. When usage cannot be settled, existing uncertain-usage rules apply.

In the workflow editor choose an Agent or Inference block, select a provider, then discover or enter the model. Use **Inference settings** for token limits, temperature, context size and reasoning. Skills and tools have separate selectors. The advanced JSON form supports provider-specific options. Use the tools, conversation history and result schema controls as needed. Provider, model and reasoning fields accept workflow bindings such as `{{vars.model}}` or `{{classifier.connection}}`. Only an operator can change a connection endpoint or authentication reference. Each resolution checks the principal, route and child scope; the journal records the connection revision, model and settings. A credential rotation preserves the connection revision. Endpoint and credential-reference changes create a new revision. A previously used session connection must retain that revision.

## Security, backup and migration

The credential store is plaintext on disk. Protect the service account, storage and backups. Config and credential directories require mode 0700 and credential files mode 0600, owned by the service user. Updates use an exclusive lock and atomic replacement. The local operator controls this Unix account. Deploy separate Unix accounts for users who should have only runner authority. Only distribute the runner token to runner clients. The terminal client reads local credentials only for the exact local loopback endpoint; operator mode is explicit. Use TLS and a secured gateway for remote access. Tool sandboxes receive their own workspace and an allowlisted process environment.

For backup, stop the writer and copy the entire data and configuration directories, external contracts and any non-default workflows or skills. Preserve permissions and SQLite sidecars. Restore the pair of databases with a compatible release before starting. A backup containing auth.json or runner.token contains live credentials.

For an existing Dapper deployment, first stop the old service and take a backup. Keep its exact workflow and skill paths, database pair, tokens, provider profiles and grants. Remove or relocate its old unit manually after stopping it; the installer refuses to replace an unmanaged unit. Install the matching profile. Before setup, run:

```bash
xin-agent config migrate-env /absolute/path/to/private-environment
xin-agent config validate
xin-agent setup --non-interactive
```

Point `XIN_STATE` at the previous private data directory during installation and migration, or restore that directory under the XDG data location. Import reads a mode-0600 literal assignment file containing both original server tokens. It rejects shell expansion and unknown keys. Consolidate split legacy settings in that file before importing. Accepted credential variables end in `_KEY`, `_SECRET` or `_TOKEN`. Keep referenced operator files at their original absolute paths. Import retains historical settings in `[legacy]` and protected references in `[legacy_credentials]`. It refuses to overwrite conflicting credentials or configuration. Existing aliases resolve under their original binding and permission rules. For old AI hosts using implicit fixture defaults, include `XIN_PROVIDER=fixture` explicitly.

Retire compatibility settings after their pinned sessions, suspended runs and published definitions are retired or replaced. Publish a new workflow revision to switch to named connections. Adding or removing providers changes the host policy revision; drain active and suspended work before changing the catalogue. The installer does not convert EF databases. Retain the matching EF executable and its database pair for historical access.

Named provider blocks also accept a `providerOptions` object for settings declared by a registered adapter. Built-in adapters reject unknown options. Reasoning overrides on Ollama and incompatible reasoning-with-tools settings on a known OpenAI model produce validation errors; additional model-specific restrictions may be reported by the upstream API.

## Troubleshooting

| Symptom | What to do |
|---|---|
| Start returns an error | Run `xin-agent logs`, then `xin-agent doctor`. Check for a port conflict, invalid config or an incompatible database pair. |
| Key stored but requests fail | Run `xin-agent provider test NAME`. For rejected access, check the API key and account’s model-list permission. For an unreachable provider, check the endpoint. Restart after changing configuration or credentials. |
| Service stopped | `status --json` reports installation information and uses null for unavailable metrics. A nonzero status exit indicates the service is not ready. Doctor continues its offline checks. |
| Model missing from list | Enter its identifier on the block. Discovery is optional. The upstream provider still decides whether the model and settings are available. |
| Workflow asks for operator approval | Launch the local editor with `--operator`, or enter a separately issued operator credential when prompted. |
