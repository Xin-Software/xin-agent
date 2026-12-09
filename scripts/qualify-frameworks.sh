#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
dotnet restore Xin.Agent.slnx --locked-mode
for configuration in Debug Release; do
    dotnet build Xin.Agent.slnx -c "$configuration" --no-restore
done
dotnet test tests/Xin.Agent.Tests -c Release --no-build
for rid in linux-x64 linux-arm64; do
    for host in Service AI; do
        dotnet publish "src/Xin.Agent.$host" -c Release -r "$rid" --self-contained --no-restore
    done
done
state=$(mktemp -d)
trap 'rm -rf -- "$state"' EXIT
for stage in start resume finish; do
    dotnet run --project tests/qualification/ElsaPersistence -c Release --no-build -- "$stage" "$state"
done
dotnet run --project tests/qualification/AgentFramework -c Release --no-build
