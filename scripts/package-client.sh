#!/usr/bin/env bash
# Run on the target Linux architecture with uv installed.
set -euo pipefail
cd "$(dirname "$0")/.."
case $(uname -sm) in 'Linux x86_64') rid=linux-x64;; 'Linux aarch64'|'Linux arm64') rid=linux-arm64;; *) exit 2;; esac
version=$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' Directory.Build.props)
dest="$PWD/artifacts/v$version"
name=xin-client-$version-$rid
stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT
uv sync --directory clients --locked --managed-python --python 3.12.15 --group build
python=clients/.venv/bin/python
"$python" -m PyInstaller --onedir --name xin --noconfirm --noupx --distpath "$stage/dist" --specpath "$stage" --workpath "$stage/build" \
    --collect-submodules textual.widgets --collect-submodules textual.drivers --collect-data textual --collect-data rich --collect-data certifi --copy-metadata xin-agent-client \
    --exclude-module tkinter --exclude-module pytest --exclude-module setuptools clients/client_main.py
release="$stage/$name"
mv "$stage/dist/xin" "$release"
# Ship regular files only so installers can reject all links in release archives.
cp scripts/install-client.sh "$release/"
"$python" - "$release" <<'PY'
import importlib.metadata as metadata
import pathlib, shutil, sys, sysconfig
root = pathlib.Path(sys.argv[1]) / "licenses"
root.mkdir()
shutil.copyfile(pathlib.Path(sysconfig.get_path("stdlib")) / "LICENSE.txt", root / "CPython.txt")
for dist in metadata.distributions():
    for item in dist.files or ():
        if item.name.lower().startswith(("license", "copying", "notice", "authors")) and ".." not in item.parts:
            target = root / dist.metadata["Name"] / item
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(dist.locate_file(item), target)
PY
# The self-contained interpreter also includes native libraries such as OpenSSL.
runtime_source=9e40cba825ca0997a01cab9f60a0b15ffb976af2
curl -fsSL --retry 3 "https://codeload.github.com/astral-sh/python-build-standalone/tar.gz/$runtime_source" -o "$stage/runtime.tar.gz"
(cd "$stage"; echo 'e748761a4826f861864c8316b2ae59f1d4a641cbe15b0582a40d36595eff6547  runtime.tar.gz' | sha256sum -c -)
mkdir "$release/licenses/runtime"
tar -xzf "$stage/runtime.tar.gz" -C "$release/licenses/runtime" --strip-components=1 --wildcards "python-build-standalone-$runtime_source/LICENSE*"
find "$release" -name direct_url.json -delete
test "$("$release/xin" version)" = "$version"
mkdir -p "$dest"
tar --dereference --hard-dereference --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner -C "$stage" -czf "$stage/$name.tar.gz" "$name"
mv "$stage/$name.tar.gz" "$dest/"
cp scripts/install-client.sh "$dest/"
(cd "$dest"; sha256sum "$name.tar.gz" install-client.sh > "checksums-$rid")
scripts/release-checksums.sh "$dest"
