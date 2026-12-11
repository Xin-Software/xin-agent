"""Measure cold startup and warm typed tool workflows with the SQLite-backed host."""

import argparse
import json
import os
from pathlib import Path
import secrets
import socket
import sqlite3
import statistics
import subprocess
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "clients"))
from connections import open_service
from xin import request


def measure(binary, directory, repetitions, startup_only=False):
    examples = ROOT / "examples/typed-workflows"
    state = directory / "state"
    operator = secrets.token_hex(32)
    env = dict(
        os.environ,
        XIN_STATE=str(state),
        XDG_CONFIG_HOME=str(directory / "config"),
        XIN_OPERATOR_TOKEN=operator,
        XIN_RUNNER_TOKEN=secrets.token_hex(32),
    )

    def admin(*args):
        subprocess.run(
            [binary, "--admin", *args], env=env, check=True, stdout=subprocess.DEVNULL
        )

    admin("setup", "--non-interactive")
    if not startup_only:
        admin("types", "register", examples / "review-result.json")
        admin("tools", "register", examples / "review-tool")
        with (directory / "config/xin-agent/config.toml").open("a") as config:
            config.write('\n[access]\noperator_grants=["tool/review_changes"]\n')
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        port = listener.getsockname()[1]
    begin = time.perf_counter()
    host = subprocess.Popen(
        [binary, "--admin", "run", "--port", str(port)],
        env=env,
        stdout=subprocess.DEVNULL,
    )
    try:
        for _ in range(300):
            try:
                connection = open_service(f"ws://127.0.0.1:{port}/v1/ws", operator)
                break
            except Exception:
                if host.poll() is not None:
                    raise
                time.sleep(0.01)
        else:
            raise TimeoutError("Server did not become ready")
        ready_seconds = time.perf_counter() - begin
        status = Path(f"/proc/{host.pid}/status").read_text()
        rss_kib = int(
            next(
                line.split()[1]
                for line in status.splitlines()
                if line.startswith("VmRSS")
            )
        )
        if startup_only:
            connection.close()
            return ready_seconds, rss_kib
        print(f"Ready {ready_seconds:.3f} s, idle RSS {rss_kib} KiB")

        def rpc(method, **body):
            return request(connection, method, body)

        samples = {}

        def record(metric, start):
            samples.setdefault(metric, []).append(1000 * (time.perf_counter() - start))

        sys.path.insert(0, str(ROOT / "tests"))
        from workflow_invocation import typed_graph, row, route, ref, ret
        for i in range(repetitions + 1):
            key = f"typed-{i}"
            work=dict(row("tool","Xin.InvokeTool","",[route("Done","Done","ret")]),
                configuration={"tool":"review_changes"},
                value={"kind":"object","properties":{"description":ref("ports.entry.done")}})
            graph=typed_graph(key,[work,ret("ret","ports.tool.Done")],schema={"$ref":"global:ReviewResult"})
            draft=rpc("workflow/manage/save",id=key,revision=0,design=graph,dataVersion=2)
            start=time.perf_counter()
            check=rpc("workflow/manage/check",id=key,revision=draft["revision"])
            assert not check["errors"],check
            if i:record("validation ms",start)
            start=time.perf_counter()
            rpc("workflow/manage/bindings",design=graph,activity="ret",schema={"$ref":"global:ReviewResult"})
            if i:record("binding discovery ms",start)
            start=time.perf_counter()
            rpc("workflow/manage/publish",id=key,revision=draft["revision"])
            if i:record("publication ms",start)
            start=time.perf_counter()
            rid=rpc("run/submit",workflow=key,input={"value":"measured input"},idempotencyKey=key)["runId"]
            for _ in range(1000):
                run=rpc("run/get",runId=rid)
                if run["state"]=="completed":break
                if run["state"] not in ("queued","running","suspended","resuming"):raise RuntimeError(run)
                time.sleep(.002)
            else:raise TimeoutError(rid)
            assert run["result"]["accepted"] is True
            if not i:continue
            record("tool workflow ms",start)
            trace=rpc("execution/trace",runId=rid)
            from datetime import datetime
            def elapsed(first,second):
                a=next(e for e in trace if e["type"]==first and (first!="block.started" or e.get("activityId")=="tool"))
                b=next(e for e in trace if e["type"]==second)
                return 1000*(datetime.fromisoformat(b["occurredAt"])-datetime.fromisoformat(a["occurredAt"])).total_seconds()
            samples.setdefault("block start to tool start ms",[]).append(elapsed("block.started","tool.started"))
            samples.setdefault("tool start to completion ms",[]).append(elapsed("tool.started","tool.completed"))
            with sqlite3.connect(state/"elsa.db") as native:
                snapshot=json.loads(native.execute("SELECT WorkflowState FROM WorkflowInstances WHERE Id=?",(rid,)).fetchone()[0])
                samples.setdefault("native value checkpoint bytes",[]).append(len(snapshot["properties"]["Xin:Values"].encode()))
        for metric, values in sorted(samples.items()):
            print(
                f"{metric}: median {statistics.median(values):.2f}, range {min(values):.2f}–{max(values):.2f}"
            )
        connection.close()
    finally:
        host.terminate()
        try: host.wait(timeout=20)
        except subprocess.TimeoutExpired:
            host.kill(); host.wait()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("binary", type=Path)
    parser.add_argument("--repetitions", type=int, default=10)
    parser.add_argument(
        "--baseline",
        type=Path,
        help="Compare clean startup with another release binary",
    )
    args = parser.parse_args()
    if args.baseline:
        measurements = {"baseline": [], "current": []}
        for i in range(5):
            order = [("baseline", args.baseline), ("current", args.binary)]
            for label, binary in order if i % 2 == 0 else reversed(order):
                with tempfile.TemporaryDirectory() as directory:
                    measurements[label].append(
                        measure(binary.resolve(), Path(directory), 0, startup_only=True)
                    )
        for label, values in measurements.items():
            ready, rss = zip(*values)
            print(
                f"{label} clean startup median {statistics.median(ready):.3f} s, RSS {statistics.median(rss)} KiB"
            )
    with tempfile.TemporaryDirectory() as directory:
        measure(args.binary.resolve(), Path(directory), args.repetitions)
