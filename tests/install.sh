#!/usr/bin/env bash
# Exercise the published native archive, offline, with a private user-manager test double.
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
version=v$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' "$root/Directory.Build.props")
case $(uname -m) in x86_64) rid=linux-x64;; aarch64) rid=linux-arm64;; esac
temp=$(mktemp -d)
export HOME=$temp/home XDG_CONFIG_HOME=$temp/config XDG_DATA_HOME=$temp/data XDG_STATE_HOME=$temp/state
unset XIN_STATE XIN_BIN_DIR XIN_INSTALL_ROOT
export XIN_RELEASE_BASE=file://$temp/releases
export PATH="$temp/mock:$HOME/.local/bin:$PATH"
trap 'if [[ -f $temp/pid ]]; then kill "$(cat "$temp/pid")" 2>/dev/null || true; fi; rm -rf "$temp"' EXIT
mkdir -p "$HOME" "$temp/mock" "$temp/releases/download"
ln -s "$root/artifacts/$version" "$temp/releases/download/$version"
cat >"$temp/mock/systemctl" <<'SH'
#!/usr/bin/env bash
set -eu
shift
case "$1" in
    show-environment|daemon-reload) exit 0;;
    is-active)
        if test -f "$TEST_PID" && kill -0 "$(<"$TEST_PID")" 2>/dev/null; then [[ $2 == --quiet ]] || echo active; exit 0; fi
        [[ $2 == --quiet ]] || echo inactive; exit 3;;
    is-failed) test -f "$TEST_PID.failed";;
    is-enabled) if [[ -f "$TEST_PID.enabled" ]]; then echo enabled; else echo disabled; fi;;
    enable) touch "$TEST_PID.enabled";;
    show) cat "$TEST_PID";;
    restart|start)
        [[ ! -f "$TEST_PID.failed" ]] || exit 0
        if [[ -f $TEST_PID ]]; then
            kill "$(<"$TEST_PID")"
            for _ in {1..100}; do
                ! curl -fsS "http://127.0.0.1:$XIN_PORT/health/ready" >/dev/null 2>&1 && break
                sleep .1
            done
        fi
        xin-agent run >"$TEST_PID.log" 2>&1 9>&- &
        echo $! >"$TEST_PID";;
    disable) rm -f "$TEST_PID.enabled"; if [[ $2 == --now && -f $TEST_PID ]]; then kill "$(<"$TEST_PID")"; rm "$TEST_PID"; fi;;
    *) exit 2;;
esac
SH
chmod +x "$temp/mock/systemctl"
export TEST_PID=$temp/pid XIN_PORT=$((20000 + RANDOM))
install_app() { bash "$root/scripts/install.sh" "$@"; }
install_app --profile core --version "$version"
xin-agent setup --non-interactive
test ! -f "$TEST_PID"
xin-agent enable
test -e "$TEST_PID.enabled" && test ! -f "$TEST_PID"
xin-agent disable
test ! -e "$TEST_PID.enabled"
touch "$TEST_PID.failed"
if xin-agent start >"$temp/start-failure" 2>&1; then exit 1; fi
grep -F 'xin-agent logs' "$temp/start-failure"
rm "$TEST_PID.failed"
xin-agent version | grep -x core
touch "$XDG_DATA_HOME/xin-agent/workflows/keep"
sum=$(sha256sum "$XDG_CONFIG_HOME/xin-agent/"{config.toml,auth.json})
install_app --version "$version"
test "$sum" = "$(sha256sum "$XDG_CONFIG_HOME/xin-agent/"{config.toml,auth.json})"
if install_app --version "$version" --profile ai; then exit 1; fi
# Synthetic later release of the same executable exercises activation without a public tag.
next=v99.0.0
dest=$temp/releases/download/$next
mkdir "$dest"
old=xin-agent-service-${version#v}-$rid
name=xin-agent-service-${next#v}-$rid
tar -xzf "$root/artifacts/$version/$old.tar.gz" -C "$temp"
mv "$temp/$old" "$temp/$name"
echo "$next" > "$temp/$name/VERSION"
echo corrupt > "$dest/$name.tar.gz"
(cd "$dest"; sha256sum "$name.tar.gz" > SHA256SUMS)
if xin-agent update --version "$next"; then exit 1; fi
xin-agent version | grep -Fx "$version"
tar -czf "$dest/$name.tar.gz" -C "$temp" "$name"
if xin-agent update --version "$next"; then exit 1; fi
(cd "$dest"; sha256sum "$name.tar.gz" > SHA256SUMS)
xin-agent start
for _ in {1..100}; do if curl -fsS "http://127.0.0.1:$XIN_PORT/health/ready" >/dev/null 2>&1; then break; fi; sleep .1; done
before=$(cat "$TEST_PID")
# Exercise the real upgrade entry point against a valid SQLite pair with an unsupported ledger revision.
mkdir -m 700 "$temp/newer-state"
python3 - "$temp/newer-state" <<'PYTEST'
from pathlib import Path
import sqlite3, sys
for name in ("xin.db", "elsa.db"):
    db = sqlite3.connect(Path(sys.argv[1]) / name)
    db.execute("PRAGMA user_version=999" if name == "xin.db" else "CREATE TABLE sample(value)")
    db.close()
PYTEST
if XIN_STATE="$temp/newer-state" xin-agent update --version "$next" >"$temp/rejected-update" 2>&1; then exit 1; fi
grep -F 'Existing state failed preflight' "$temp/rejected-update"
test "$before" = "$(cat "$TEST_PID")"
xin-agent version | grep -Fx "$version"
xin-agent status --json >"$temp/status"
python3 - "$temp/status" <<'PYTEST'
import json, sys
summary = json.load(open(sys.argv[1]))
assert summary["Ready"] and summary["Profile"] == "core", summary
assert summary["Active executions"] == 0 and summary["Memory (MiB)"] > 0
PYTEST
xin-agent update --check --version "$next" | grep 'Installation available'
test "$before" = "$(cat "$TEST_PID")"
xin-agent version | grep -Fx "$version"
versions="$HOME/.local/lib/xin-agent/versions"
mkdir "$versions/v0.0.1-core" "$versions/unmanaged"
touch "$versions/v0.0.1-core/ARCHIVE-SHA256" "$versions/v0.0.1-core/xin-agent" "$versions/unmanaged/keep"
chmod +x "$versions/v0.0.1-core/xin-agent"
xin-agent update --version "$next"
test -d "$versions/$version-core" && test ! -e "$versions/v0.0.1-core" && test -f "$versions/unmanaged/keep"
test "$before" != "$(cat "$TEST_PID")"
test "$sum" = "$(sha256sum "$XDG_CONFIG_HOME/xin-agent/"{config.toml,auth.json})"
test -f "$XDG_DATA_HOME/xin-agent/workflows/keep" && test -s "$XDG_DATA_HOME/xin-agent/xin.db"
xin-agent uninstall
test -s "$XDG_CONFIG_HOME/xin-agent/auth.json" && test -f "$XDG_DATA_HOME/xin-agent/workflows/keep"
install_app --version "$version"
xin-agent version | grep -x ai
test ! -f "$TEST_PID"
echo 'Native install, checksum and extraction failures, upgrade, service lifecycle and preservation passed.'
