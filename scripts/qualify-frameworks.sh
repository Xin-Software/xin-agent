#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/.."
dotnet restore Xin.Agent.slnx --locked-mode
dotnet test tests/Xin.Agent.Tests -c Release --no-restore
for rid in linux-x64 linux-arm64; do
    dotnet publish Xin.Agent.slnx --configuration Release --runtime "$rid" --self-contained --no-restore
done

case "$(uname -m)" in
    x86_64) native=linux-x64 ;;
    aarch64) native=linux-arm64 ;;
    *) echo "Expected a Linux x64 or ARM64 qualification host" >&2; exit 2 ;;
esac
state=$(mktemp -d)
trap 'rm -rf -- "$state"' EXIT
workflow=spikes/WorkflowHost/bin/Release/net10.0/$native/publish/WorkflowHost
"$workflow" start "$state"
"$workflow" resume "$state"
"$workflow" finish "$state"
spikes/AgentQualification/bin/Release/net10.0/$native/publish/AgentQualification
