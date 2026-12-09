# Using the Xin client

The terminal interface is retained with its existing qualification coverage. New workflow authoring development takes place in the [web workspace](../clients/web/README.md).


Install the client on the machine with your terminal. The server can run elsewhere. Releases provide separate native Linux archives for glibc systems. The installer uses Bash, curl, GNU tar, coreutils and flock. It selects a matching archive, verifies the release checksum, checks the staged executable and activates it under `~/.local/lib/xin/current`. The launcher is `~/.local/bin/xin`. Add this directory to your PATH if prompted. [Public and private installation commands](../README.md)

## Connect

Run `xin`. A discovered local installation pre-fills the address and runner access. Choose **Connect**. If the service is stopped, use `xin-agent status` and `xin-agent start` on the server.

For a remote server, enter a name, hostname and runner token. HTTPS and WSS are supported. An ordinary hostname selects TLS and the standard workflow endpoint. An explicit URL can include a reverse-proxy path. **Test** checks the handshake and capabilities without starting a workflow. **Save** keeps a profile even when the server is offline. Only a successful connection establishes availability.

Run `xin servers` or press **F8** to add, edit, rename, remove or select a default. Enter a replacement runner token to rotate it. Changing a server's address requires a credential for the new address. Successful connections become the default. Run `xin connect "Local workstation"` to choose a saved server by name.

| Command | Opens |
|---|---|
| `xin` or `xin chat` | Conversations on the default server, including the last selected session when accessible |
| `xin workflows` | Workflow editor with an explicit operator unlock |
| `xin activity` | Selected execution and activity drawer |
| `xin pending` or F7 | Pending human requests visible to your principal |
| `xin servers` | Offline connection manager |
| `xin doctor` | Local profile and credential checks, plus a live probe of the default server |

Open a session to respond to its pending request. Runner access is sufficient for ordinary conversation. Remote operator tokens are entered separately when requested and live in memory for that connection. Use `xin --operator` to explicitly permit using the protected local operator credential for a local profile. Switching servers closes both connections and constructs a fresh session view. A temporary disconnect on the same server reopens the connection and reads execution history from the last cursor. Check the affected run before manually retrying an interrupted submission.

## Credentials and preferences

Preferences and recent session selections live in `$XDG_CONFIG_HOME/xin/config.toml`, defaulting to `~/.config/xin/config.toml`. Saved remote runner tokens live in sibling `auth.json`. The client checks ownership, private directory mode (0700), file mode (0600), file type and links. Locked, atomic writes preserve concurrent profile updates. A local profile references the server's private runner credential directly.

The credential file contains **plaintext** protected by account permissions. Protect the workstation and its backups accordingly. The client never needs inference provider credentials.

## Compatibility and troubleshooting

Client 0.3 uses Xin protocol 1 and requires sessions, execution replay and tracing. It checks the advertised features before enabling workflow authoring. Tested server baselines are 0.2.1 and 0.3.0. Basic connection, session listing and editor entry also passed with the 0.2.0 release. Later features such as session renaming require a server that implements them. The handshake currently advertises protocol and features. Identify a server by its verified endpoint and local profile name. Inspect its application version with `xin-agent version` on the host.

- **Authentication rejected** — verify the selected endpoint and rotate the matching runner token. A stored token alone cannot establish access.
- **TLS verification failed** — check the certificate chain and hostname. For private authorities configure the trusted CA (for example through `SSL_CERT_FILE`). Remote connections require TLS.
- **Server unavailable** — check DNS, network, gateway WebSocket support and service readiness. Select **Test** or another profile without changing server state.
- **Incompatible server** — compare protocol and feature requirements, then update the affected application. Server upgrades are managed independently.

## Update and remove

Use `xin update --check` and `xin update`. Select a particular release with `xin update --version vX.Y.Z`. Re-running the client installer uses the same mechanism. One previous managed version is retained. Use `xin uninstall` to remove the launcher and managed binaries. Add `--purge` and type the requested confirmation to delete local profiles and tokens. Use `xin-agent update` and `xin-agent uninstall` on the server for server administration.

A fresh standalone installation on Ubuntu x64 produced the following output.

```console
$ xin doctor
Client 0.3.0 · configuration and credential permissions checked
No default connection. Run xin servers to add one.
```
