#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
version=$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' Directory.Build.props)
test -n "$version"
dest="artifacts/v$version"
mkdir -p "$dest"
stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT
for rid in linux-x64 linux-arm64; do
    for app in Service AI; do
        binary="Xin.Agent.$app"
        name="xin-agent-${app,,}-$version-$rid"
        root="$stage/$name"
        mkdir -p "$root/bin" "$root/clients"
        dotnet publish "src/$binary" -c Release -r "$rid" --self-contained --no-restore -o "$root/bin"
        test -x "$root/bin/$binary"
        if find "$root/bin" \( -iname '*testhost*' -o -iname 'xunit*' -o -name 'Xin.Agent.Tests*' -o -name 'ModuleAuthoring*' -o -name 'ElsaPersistence*' -o -name 'AgentFramework*' \) -print | grep .; then
            exit 1
        fi
        cp deploy/xin-agent scripts/install.sh "$root/"
        echo "v$version" > "$root/VERSION"
        if [[ $app == AI ]]; then echo ai; else echo core; fi > "$root/PROFILE"
        cp -a docs examples deploy "$root/"
        cp clients/xin.py clients/xin_tui.py clients/workflow_editor.py clients/workflow_forms.py "$root/clients/"
        tar --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner -C "$stage" -czf "$stage/$name.tar.gz" "$name"
        mv "$stage/$name.tar.gz" "$dest/"
        rm -r "$root"
    done
done
cp scripts/install.sh "$dest/"
(cd "$dest" && sha256sum install.sh xin-agent-*-"$version"-linux-*.tar.gz > SHA256SUMS && sha256sum -c SHA256SUMS)
