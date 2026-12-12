#!/usr/bin/env python3
"""Native memory investigation: real SQLite, SIGKILL after each durable stage.

Qualifies native storage and the strict production adapter when XIN_NATIVE_DRIVER=strict.
Broader service, tool and browser qualification is separate; public limits are unchanged. Run from any directory; optional output path retains raw results.
"""
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import time

project = Path(__file__).resolve().parent
subprocess.run(["dotnet", "build", str(project), "-c", "Release", "--no-restore"], check=True)
dll = project / "bin/Release/net11.0/ElsaPorts.dll"
results = []
with tempfile.TemporaryDirectory(prefix="xin-native-memory-") as temporary:
    state = Path(temporary)
    for index, phase in enumerate(["memory-start", "memory-resume", "memory-resume", "memory-resume"]):
        log = state / f"stage-{index}.log"
        started = time.monotonic()
        peak = 0
        with log.open("w") as output:
            process = subprocess.Popen(["dotnet", str(dll), phase, str(state)], stdout=output, stderr=subprocess.STDOUT,
                                       env={**os.environ, "XIN_MEMORY_HOLD": "1", "DOTNET_TieredCompilation": "0"})
            try:
                while "MEMORY_DURABLE_READY" not in log.read_text():
                    if process.poll() is not None or time.monotonic() - started > 90:
                        raise AssertionError(log.read_text())
                    try:
                        status = Path(f"/proc/{process.pid}/status").read_text()
                        peak = max(peak, next(int(line.split()[1]) * 1024 for line in status.splitlines() if line.startswith("VmHWM:")))
                    except (FileNotFoundError, StopIteration):
                        pass
                    time.sleep(.02)
            finally:
                process.kill()
                process.wait()
        observations = [json.loads(line) for line in log.read_text().splitlines() if line.startswith('{"phase"')]
        with sqlite3.connect(state / "memory.db") as database:
            rows = database.execute("select Id,SubStatus,length(cast(WorkflowState as blob)),WorkflowState from WorkflowInstances order by Id").fetchall()
            assert len(rows) == 13, rows
            assert not database.execute("select 1 from BookmarkQueueDeadLetterItems").fetchall()
            if index == 3:
                assert all(row[1] == "Finished" for row in rows), rows
                loop = json.loads(next(row[3] for row in rows if row[0] == "native-memory-loop"))
                assert loop["output"]["freshIterations"] == 3, loop
                for name in ["join", "background-join"]:
                    joined = json.loads(next(row[3] for row in rows if row[0] == "native-memory-" + name))
                    value = json.loads(joined["output"]["join"])
                    assert value["Value"]["case"] == "failure" and len(value["Contributions"]) == 2, value
            results.append({"stage": index, "phase": phase, "wallMsIncludingStartupAndPolling": (time.monotonic()-started)*1000,
                            "peakRssBytes": peak, "databaseBytes": sum(p.stat().st_size for p in state.glob("memory.db*")),
                            "workflowStateBytes": sum(row[2] for row in rows), "observations": observations})
report = {"runtime": "11.0.1", "sdk": "11.0.101", "elsa": "3.11.0", "configuration": "Release",
          "termination": "SIGKILL after persisted stage, before host shutdown", "stages": results}
if len(sys.argv) > 1:
    Path(sys.argv[1]).write_text(json.dumps(report, indent=2) + "\n")
print("PASS: 13 native-memory workflows, 4 process lifetimes, SIGKILL recovery, strict joins, loop isolation and background completion")
