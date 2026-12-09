#!/usr/bin/env bash
# Generate a usable manifest for a client-only, server-only or combined staging directory.
set -euo pipefail
cd "$1"
exec 9<.
flock -x 9
shopt -s nullglob
assets=(install*.sh xin-*.tar.gz)
(( ${#assets[@]} > 1 ))
manifest=$(mktemp .checksums.XXXXXXXX)
trap 'rm -f "$manifest"' EXIT
sha256sum "${assets[@]}" > "$manifest"
mv -f "$manifest" SHA256SUMS
