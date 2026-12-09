#!/usr/bin/env bash
# Exercise opt-in joint installation and independent lifecycles against native release assets.
set -euo pipefail
cd "$(dirname "$0")/.."
case $(uname -m) in x86_64) rid=linux-x64;; aarch64|arm64) rid=linux-arm64;; *) exit 2;; esac
version=v$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' Directory.Build.props)
base=$(mktemp -d)
trap 'rm -rf "$base"' EXIT
export HOME="$base/home" XDG_CONFIG_HOME="$base/conf" XDG_DATA_HOME="$base/data" XDG_STATE_HOME="$base/state"
unset XIN_INSTALL_ROOT XIN_BIN_DIR XIN_STATE
export XIN_RELEASE_BASE=file://$base/releases
release=$base/releases/download/$version
mkdir -p "$HOME" "$base/mock" "$release"
export PATH="$base/mock:$HOME/.local/bin:$PATH"
printf '#!/bin/sh\nexit 1\n' > "$base/mock/systemctl"
chmod +x "$base/mock/systemctl"
for asset in "${1:-artifacts}/$version/xin-agent-service-${version#v}-$rid.tar.gz" "artifacts/$version/xin-client-${version#v}-$rid.tar.gz"; do
    cp "$asset" "$release"
done
(cd "$release"; sha256sum *.tar.gz > SHA256SUMS)
scripts/install.sh --profile core --version "$version" --with-client
xin version | grep -Fx "${version#v}"
test ! -e "$HOME/.local/lib/xin-agent/current/clients"
xin-agent setup --non-interactive
echo 'session sentinel' >"$XDG_DATA_HOME/xin-agent/keep"
hashes=$(sha256sum "$XDG_CONFIG_HOME/xin-agent/auth.json" "$XDG_DATA_HOME/xin-agent/keep")
xin uninstall
if xin-agent editor 2>"$base/guide"; then exit 1; fi
grep 'install-client.sh' "$base/guide" >/dev/null
test "$hashes" = "$(sha256sum "$XDG_CONFIG_HOME/xin-agent/auth.json" "$XDG_DATA_HOME/xin-agent/keep")"
scripts/install.sh --version "$version" --with-client
mkdir -m 700 "$XDG_CONFIG_HOME/xin"
echo 'schema_version = 1' > "$XDG_CONFIG_HOME/xin/config.toml"
chmod 600 "$XDG_CONFIG_HOME/xin/config.toml"
xin-agent uninstall
xin version | grep -Fx "${version#v}"
grep -Fx 'schema_version = 1' "$XDG_CONFIG_HOME/xin/config.toml"
echo 'Combined installation and independent removal passed.'
