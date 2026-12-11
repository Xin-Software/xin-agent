#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
case "$(uname -m)" in
    x86_64) rid=linux-x64 ;;
    aarch64) rid=linux-arm64 ;;
    *) exit 2 ;;
esac
for app in Xin.Agent.Service Xin.Agent.AI; do
    python3 tests/service_smoke.py "src/$app/bin/Release/net11.0/$rid/publish/$app"
done
