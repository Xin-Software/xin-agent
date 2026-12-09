#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
./scripts/qualify-frameworks.sh
./scripts/test-services.sh
for suite in workflow_invocation workflow_authoring workflow_editor_smoke tui_smoke openai_session_smoke; do
    python3 "tests/$suite.py"
done
python3 tests/qualification/ModuleAuthoring/verify.py
dotnet format Xin.Agent.slnx --no-restore --verify-no-changes --severity warn
./scripts/package-release.sh
