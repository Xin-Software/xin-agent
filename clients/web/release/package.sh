#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
version=${1:?usage: package.sh VERSION OUTPUT_DIRECTORY}
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
mkdir -p "${2:?supply output directory}"
out=$(realpath "$2")
case "$(go env GOOS)/$(go env GOARCH)" in linux/amd64) rid=linux-x64;; linux/arm64) rid=linux-arm64;; *) exit 2;; esac
name=xin-web-$version-$rid
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/$name/licenses"
CGO_ENABLED=0 go build -mod=readonly -trimpath -ldflags="-s -w -X main.version=$version" -o "$tmp/$name/xin-web" .
cp release/install-web.sh "$tmp/$name/"
cp static/vendor/*LICENSE "$(go env GOROOT)/LICENSE" "$tmp/$name/licenses/"
while read -r module dir; do
    [[ -n $dir ]] || continue
    license=$(find "$dir" -maxdepth 1 \( -iname 'licen[cs]e*' -o -name COPYING \) -print -quit)
    cp "$license" "$tmp/$name/licenses/${module//\//-}.txt"
done < <(go list -m -f '{{if not .Main}}{{.Path}} {{.Dir}}{{end}}' all)
tar --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner -czf "$out/$name.tar.gz" -C "$tmp" "$name"
cp release/install-web.sh "$out/"
(cd "$out"; sha256sum "$name.tar.gz" install-web.sh >"web-checksums-$rid")
