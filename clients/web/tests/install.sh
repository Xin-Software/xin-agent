#!/usr/bin/env bash
set -euo pipefail
assets=$(realpath "${1:?release directory}")
version=${2:?release version}
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
up=99.0.1
release=$tmp/releases/download
mkdir -p "$release/v$version" "$release/v$up" "$tmp/candidate"
cp "$assets"/xin-web-*.tar.gz "$release/v$version/"
(cd "$release/v$version"; sha256sum *.tar.gz >SHA256SUMS)
# Stage a real newer executable before isolating the simulated user's HOME.
"$(dirname "$0")/../release/package.sh" "$up" "$tmp/candidate"
export HOME=$tmp/account XDG_CONFIG_HOME=$tmp/config XIN_RELEASE_BASE=file://$tmp/releases
mkdir -p "$HOME" "$XDG_CONFIG_HOME/xin-web" "$XDG_CONFIG_HOME/xin-agent"
echo independent > "$XDG_CONFIG_HOME/xin-agent/sentinel"
echo '{"runner":"qualification-only"}' > "$XDG_CONFIG_HOME/xin-web/auth.json"
echo 'schema_version = 1' > "$XDG_CONFIG_HOME/xin-web/config.toml"
original=$(sha256sum "$XDG_CONFIG_HOME"/xin-web/{auth.json,config.toml})
chmod 600 "$XDG_CONFIG_HOME/xin-web/auth.json"
for i in 1 2; do bash "$assets/install-web.sh" --version "$version"; done
client=$HOME/.local/bin/xin-web
test "$("$client" version)" = "$version"
"$client" update --check --version "$up"
if "$client" update --version "$up"; then exit 1; fi
cp "$tmp/candidate"/xin-web-*.tar.gz "$release/v$up/"
(cd "$release/v$up"; sha256sum *.tar.gz >SHA256SUMS)
archive=$(basename "$tmp/candidate"/xin-web-*.tar.gz)
echo invalid > "$release/v$up/$archive"
if "$client" update --version "$up"; then exit 1; fi
# Even a matching checksum does not authorize a symbolic link in the archive.
name=${archive%.tar.gz}
mkdir "$tmp/$name"; ln -s /dev/null "$tmp/$name/xin-web"
tar -czf "$release/v$up/$archive" -C "$tmp" "$name"
(cd "$release/v$up"; sha256sum *.tar.gz >SHA256SUMS)
if "$client" update --version "$up"; then exit 1; fi
test "$("$client" version)" = "$version"
cp "$tmp/candidate/$archive" "$release/v$up/"
(cd "$release/v$up"; sha256sum *.tar.gz >SHA256SUMS)
"$client" update --version "$up"
test "$("$client" version)" = "$up"
test -x "$HOME/.local/lib/xin-web/versions/v$version/xin-web"
"$client" uninstall
test ! -e "$client"
test "$(cat "$XDG_CONFIG_HOME/xin-agent/sentinel")" = independent
test "$(sha256sum "$XDG_CONFIG_HOME"/xin-web/{auth.json,config.toml})" = "$original"
