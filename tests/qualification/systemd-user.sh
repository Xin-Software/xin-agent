#!/usr/bin/env bash
set -euo pipefail
if ! command -v systemd-run >/dev/null || ! systemctl --user show-environment >/dev/null 2>&1; then
    echo "Native user service test skipped (no user manager)."
    exit 0
fi
case $(uname -m) in x86_64) rid=linux-x64;; aarch64) rid=linux-arm64;; esac
base=$(mktemp -d "$HOME/.xin-qual-XXXXXXXX")
unit=xin-qual-$(basename "$base")
trap 'systemctl --user stop "$unit" >/dev/null 2>&1 || true; rm -rf "$base"' EXIT
port=$((22000 + RANDOM))
binary=$PWD/src/Xin.Agent.AI/bin/Release/net11.0/$rid/publish/Xin.Agent.AI
export XDG_CONFIG_HOME=$base/config XDG_DATA_HOME=$base/data
"$binary" --admin setup --non-interactive
systemd-run --user --quiet --collect --unit="$unit" -p Type=exec -p ProtectSystem=strict -p ProtectHome=read-only -p NoNewPrivileges=yes -p PrivateTmp=yes -p UMask=0077 -p "ReadWritePaths=$base/data/xin-agent" -E "XDG_CONFIG_HOME=$XDG_CONFIG_HOME" -E "XDG_DATA_HOME=$XDG_DATA_HOME" "$binary" --admin run --port "$port"
for _ in {1..100}; do
    if curl -fsSI "http://127.0.0.1:$port/health/ready" 2>/dev/null | grep -Fqi "X-Xin-Pid: $(systemctl --user show "$unit" -p MainPID --value)"; then echo 'Native user systemd sandbox ready'; exit 0; fi
    sleep 0.2
done
journalctl --user-unit="$unit" --no-pager -n 10
exit 1
