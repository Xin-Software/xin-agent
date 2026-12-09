#!/usr/bin/env bash
# Qualify the native bundle with a private release mirror and isolated user directories.
set -euo pipefail
cd "$(dirname "$0")/.."
version=v$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' Directory.Build.props)
case $(uname -m) in x86_64) rid=linux-x64;; aarch64|arm64) rid=linux-arm64;; *) exit 2;; esac
name=xin-client-${version#v}-$rid
base=$(mktemp -d)
mirror_pid=
trap 'if [[ -n $mirror_pid ]]; then kill "$mirror_pid" 2>/dev/null || true; wait "$mirror_pid" 2>/dev/null || true; fi; rm -rf "$base"' EXIT
export HOME="$base/home" XDG_CONFIG_HOME="$base/config" XDG_STATE_HOME="$base/state" XDG_DATA_HOME="$base/data"
export XIN_RELEASE_BASE=file://$base/releases
download=$base/releases/download/$version
mkdir -p "$download" "$HOME" "$base/path"
cp "artifacts/$version/$name.tar.gz" "$download/"
cp "artifacts/$version/checksums-$rid" "$download/SHA256SUMS"
# The isolated PATH contains only installer prerequisites.
for utility in bash uname realpath stat mkdir flock curl awk mktemp rm sha256sum tar gzip mv ln readlink sort tail; do
    ln -s "$(command -v "$utility")" "$base/path/$utility"
done
install_client() { PATH="$base/path" bash scripts/install-client.sh --version "$version" "$@"; }
client=$HOME/.local/bin/xin
lib=$HOME/.local/lib/xin
install_client
test "$("$client" version)" = "${version#v}"
python3 tests/client_terminal.py "$client"
test ! -e "$XDG_CONFIG_HOME/xin-agent" && test ! -e "$XDG_DATA_HOME/xin-agent"
# Exercise the latest stable redirect used by GitHub Releases.
python3 - "$base" "$version" <<'PYMIRROR' &
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path
import sys
class Latest(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path == "/latest":
            self.send_response(302)
            self.send_header("Location", "/tag/" + sys.argv[2])
        else:
            self.send_response(200 if self.path == "/tag/" + sys.argv[2] else 404)
        self.end_headers()
with HTTPServer(("127.0.0.1", 0), Latest) as server:
    Path(sys.argv[1], "port").write_text(str(server.server_port))
    server.serve_forever()
PYMIRROR
mirror_pid=$!
for _ in {1..50}; do [[ -s "$base/port" ]] && break; sleep .1; done
XIN_RELEASE_BASE="http://127.0.0.1:$(<"$base/port")" "$client" update --check | grep 'Already installed'
install_client | grep 'Already installed'
"$client" update --check --version "$version"
mkdir -p "$XDG_DATA_HOME/xin-agent" "$XDG_CONFIG_HOME/xin"
chmod 700 "$XDG_CONFIG_HOME/xin"
echo 'existing server data' >"$XDG_DATA_HOME/xin-agent/sentinel"
echo 'schema_version = 1' >"$XDG_CONFIG_HOME/xin/config.toml"
echo '{}' >"$XDG_CONFIG_HOME/xin/auth.json"
chmod 600 "$XDG_CONFIG_HOME/xin/"*
sums=$(sha256sum "$XDG_CONFIG_HOME/xin/"* "$XDG_DATA_HOME/xin-agent/sentinel")
# Simulate an earlier layout. Update through the actual installed command.
mv "$lib/versions/$version" "$lib/versions/v0.0.1"
ln -sfn versions/v0.0.1 "$lib/current"
"$client" update --check --version "$version" | grep -F "Available: $version"
test "$(readlink "$lib/current")" = versions/v0.0.1
mv "$download/$name.tar.gz" "$base/good.tar.gz"
if "$client" update --version "$version"; then exit 1; fi
echo broken > "$download/$name.tar.gz"
if "$client" update --version "$version"; then exit 1; fi
mkdir "$base/$name"
ln -s "$XDG_DATA_HOME/xin-agent/sentinel" "$base/$name/link"
tar czf "$download/$name.tar.gz" -C "$base" "$name"
(cd "$download"; sha256sum "$name.tar.gz" > SHA256SUMS)
if "$client" update --version "$version"; then exit 1; fi
test "$(readlink "$lib/current")" = versions/v0.0.1
mv "$base/good.tar.gz" "$download/$name.tar.gz"
cp "artifacts/$version/checksums-$rid" "$download/SHA256SUMS"
"$client" update --version "$version"
test -d "$lib/versions/v0.0.1" && test "$(readlink "$lib/current")" = "versions/$version"
"$client" uninstall
test ! -e "$client" && test ! -L "$client" && test ! -e "$lib/current"
test "$sums" = "$(sha256sum "$XDG_CONFIG_HOME/xin/"* "$XDG_DATA_HOME/xin-agent/sentinel")"
echo "Native $rid standalone installation, terminal, update, recovery and uninstall passed."
