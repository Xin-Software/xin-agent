#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
./scripts/qualify-frameworks.sh
./scripts/test-services.sh
for suite in workflow_context context_faults workflow_invocation workflow_authoring workflow_outcomes workflow_templates workflow_builtins workflow_receipts workflow_scheduling workflow_construction workflow_native_memory workflow_cancellation workflow_operational workflow_background execution_records execution_record_notifications workflow_loops openai_session_smoke; do
    python3 "tests/$suite.py"
done
python3 tests/qualification/ModuleAuthoring/verify.py
dotnet format Xin.Agent.slnx --no-restore --verify-no-changes --severity warn
python3 tests/administration.py
python3 tests/registered_tools.py
./scripts/package-release.sh
./tests/install.sh
./tests/qualification/systemd-user.sh
