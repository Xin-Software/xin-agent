#!/usr/bin/env bash
set -euo pipefail
umask 077
die() { echo "Xin client: $*" >&2; exit 1; }
version=latest
check=false
uninstall=false
purge=false
while (($#)); do
    case $1 in
        --check) check=true; shift ;;
        --version) version=${2:?Supply a version}; shift 2 ;;
        --uninstall) uninstall=true; shift ;;
        --purge) purge=true; shift ;;
        --help) echo 'install-client.sh [--version vX.Y.Z] [--check]'; exit 0 ;;
        *) die "Unknown option: $1" ;;
    esac
done
[[ $(uname -s) == Linux ]] || die 'Linux is required.'
case $(uname -m) in x86_64) rid=linux-x64;; aarch64|arm64) rid=linux-arm64;; *) die 'Unsupported CPU architecture.';; esac
lib=$HOME/.local/lib/xin
bin=$HOME/.local/bin
config=${XDG_CONFIG_HOME:-$HOME/.config}/xin
owned_dir() {
    [[ $1 == /* && $(realpath -m -- "$1") == "$1" ]] || die "Unsafe directory: $1"
    if [[ -e $1 ]]; then
        [[ -d $1 && -O $1 ]] || die "Unexpected directory owner or type: $1"
        local mode; mode=$(stat -c %a "$1")
        (( (8#$mode & 022) == 0 )) || die "Unsafe write permissions: $1"
    fi
}
owned_dir "$lib"
owned_dir "$lib/versions"
owned_dir "$bin"
if [[ -e "$bin/xin" || -L "$bin/xin" ]]; then
    [[ -L "$bin/xin" && $(readlink "$bin/xin") == "$lib/current/xin" ]] || die 'The xin entry point belongs to another installation.'
fi
if ! $check; then
    mkdir -p "$lib/versions"
    exec 9<"$lib"
    flock -x 9
fi
previous=
if [[ -L "$lib/current" || -e "$lib/current" ]]; then
    previous=$(readlink "$lib/current") || die 'Unrecognised installation.'
    [[ $previous =~ ^versions/v[0-9]+\.[0-9]+\.[0-9]+$ && -f "$lib/$previous/ARCHIVE-SHA256" ]] || die 'Unrecognised active version.'
fi
prune() {
    local d
    for d in "$lib"/versions/v*; do
        [[ -d "$d" && ! -L "$d" && ${d##*/} =~ ^v[0-9]+\.[0-9]+\.[0-9]+$ &&
           -f "$d/ARCHIVE-SHA256" && -f "$d/install-client.sh" && -x "$d/xin" ]] || continue
        [[ "$d" == "$lib/$1" || "$d" == "$lib/$2" ]] || rm -rf -- "$d"
    done
}
if $uninstall; then
    [[ -n $previous ]] || die 'No standalone client installation found.'
    if $purge; then
        owned_dir "$config"
        read -r -p "Type DELETE to erase client connections and tokens: " confirm </dev/tty
        [[ $confirm == DELETE ]] || die 'Cancelled.'
        rm -f -- "$config/config.toml" "$config/auth.json"
        # Keep the lock inode stable for any client process still using this directory.
    fi
    rm -f -- "$bin/xin" "$lib/current"
    prune '' ''
    echo 'Client binaries removed.'
    exit 0
fi
$purge && die '--purge requires uninstall.'
base=${XIN_RELEASE_BASE:-https://github.com/Xin-Software/xin-agent/releases}
repo=Xin-Software/xin-agent
github=false
[[ $base != "https://github.com/$repo/releases" ]] || github=true
fetch() { curl -fsSL --retry 2 --connect-timeout 10 "$@"; }
if [[ $version == latest ]]; then
    if resolved=$(fetch -o /dev/null -w '%{url_effective}' "$base/latest"); then version=${resolved##*/};
    elif $github && command -v gh >/dev/null; then version=$(gh release view --repo "$repo" --json tagName --jq .tagName)
    else die 'Cannot resolve latest release. For private releases sign in with gh or use a release mirror.'; fi
fi
version=v${version#v}
[[ $version =~ ^v[0-9]+\.[0-9]+\.[0-9]+$ ]] || die 'Expected a stable release vX.Y.Z.'
[[ $(printf '%s\n' v0.3.0 "$version" | sort -V | tail -1) == "$version" ]] || die 'Standalone clients are available from v0.3.0.'
name=xin-client-${version#v}-$rid
echo "Xin client $version · $rid"
if [[ $previous == "versions/$version" && -x "$bin/xin" ]]; then echo 'Already installed.'; exit 0; fi
if [[ -n $previous && $(printf '%s\n' "${previous##*/}" "$version" | sort -V | tail -1) != "$version" ]]; then die 'Refusing client downgrade.'; fi
$check && { echo "Available: $version. Run xin update to install."; exit 0; }
stage=$(mktemp -d "$lib/.stage.XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT
asset() {
    if fetch "$base/download/$version/$1" -o "$stage/$1"; then return; fi
    if $github && command -v gh >/dev/null; then
        gh release download "$version" --repo "$repo" --pattern "$1" --output "$stage/$1" --clobber
    else die "Could not download $1. Current client preserved."; fi
}
echo 'Downloading and verifying the client…'
asset SHA256SUMS
asset "$name.tar.gz"
digest=$(awk -v f="$name.tar.gz" '$2 == f {print $1}' "$stage/SHA256SUMS")
[[ $digest =~ ^[a-fA-F0-9]{64}$ ]] || die 'Missing or ambiguous checksum.'
(cd "$stage"; printf '%s  %s.tar.gz\n' "$digest" "$name" | sha256sum -c -)
LC_ALL=C tar -tzf "$stage/$name.tar.gz" --quoting-style=escape | awk -v p="$name/" 'index($0,p)!=1 || /(^|\/)\.\.?($|\/)|\\/ {bad=1} END {exit bad}' || die 'Unsafe archive path.'
LC_ALL=C tar -tvzf "$stage/$name.tar.gz" | awk '!/^[-d]/ {bad=1} END {exit bad}' || die 'Unsafe archive member.'
tar -xzf "$stage/$name.tar.gz" -C "$stage" --no-same-owner --no-same-permissions
release=$stage/$name
target=$lib/versions/$version
[[ -x "$release/xin" && -f "$release/install-client.sh" && $("$release/xin" version) == "${version#v}" ]] || die 'Staged client failed its startup check.'
if [[ -e $target ]]; then
    [[ ! -L $target && $(<"$target/ARCHIVE-SHA256") == "$digest" ]] || die 'Existing version differs.'
else
    echo "$digest" >"$release/ARCHIVE-SHA256"
    mv "$release" "$target"
fi
mkdir -p "$bin"
[[ -L "$bin/xin" ]] || ln -s "$lib/current/xin" "$bin/xin"
ln -s "versions/$version" "$stage/current"
mv -Tf "$stage/current" "$lib/current"
prune "versions/$version" "$previous"
echo "Installed $version. Run xin to connect to a server."
case ":$PATH:" in *":$bin:"*) ;; *) echo "Add $bin to PATH.";; esac
