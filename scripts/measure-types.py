"""Measure cold startup and warm typed/legacy workflows with the same SQLite-backed host."""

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

        with sqlite3.connect(state / "xin.db") as db:
            for i in range(repetitions + 1):
                for typed in (True, False) if i % 2 else (False, True):
                    label = "typed" if typed else "legacy"
                    key = f"{label}-{i}"
                    args = {"description": "measured input"}
                    row = dict(
                        id="tool",
                        title="Review",
                        kind="Xin.InvokeTool",
                        configuration={"tool": "review_changes"},
                        text="" if typed else json.dumps(args),
                        routes=[dict(id="Done", label="Done", to="$finish")],
                    )
                    graph = dict(id=key, title=key, start="tool", rows=[row])
                    if typed:
                        row["value"] = {
                            "kind": "object",
                            "properties": {
                                "description": {
                                    "kind": "literal",
                                    "value": args["description"],
                                }
                            },
                        }
                        graph["data"] = {
                            "version": 2,
                            "variables": [],
                            "result": {"$ref": "global:ReviewResult"},
                        }
                    draft = rpc(
                        "workflow/manage/save", id=key, revision=0, design=graph
                    )
                    if typed:
                        start = time.perf_counter()
                        check = rpc(
                            "workflow/manage/check", id=key, revision=draft["revision"]
                        )
                        assert not check["errors"], check
                        if i:
                            record("typed validation ms", start)
                        start = time.perf_counter()
                        rpc(
                            "workflow/manage/bindings",
                            design=graph,
                            activity="tool",
                            schema={"type": "string"},
                            after=True,
                        )
                        if i: record("typed binding discovery ms",start)
                    start = time.perf_counter()
                    rpc("workflow/manage/publish", id=key, revision=draft["revision"])
                    if i:
                        record(label + " publication ms", start)
                    start = time.perf_counter()
                    rid = rpc("run/submit", workflow=key, idempotencyKey=key)["runId"]
                    for _ in range(1000):
                        run = rpc("run/get", runId=rid)
                        if run["state"] == "completed":
                            break
                        if run["state"] not in ("queued", "running"):
                            raise RuntimeError(run)
                        time.sleep(0.002)
                    else:
                        raise TimeoutError(rid)
                    if not i:
                        continue
                    record(label + " tool workflow ms", start)
                    times = dict(
                        db.execute(
                            "SELECT type,occurred FROM journal WHERE run=?", (rid,)
                        )
                    )
                    from datetime import datetime

                    def elapsed(a, b):
                        return (
                            1000
                            * (
                                datetime.fromisoformat(times[b])
                                - datetime.fromisoformat(times[a])
                            ).total_seconds()
                        )

                    samples.setdefault(
                        label + " block start to tool start ms", []
                    ).append(elapsed("block.started", "tool.started"))
                    samples.setdefault(
                        label + " tool start to completion ms", []
                    ).append(elapsed("tool.started", "tool.completed"))
                    size = db.execute(
                        "SELECT SUM(length(CAST(value AS BLOB))) FROM block_values WHERE run=?",
                        (rid,),
                    ).fetchone()[0]
                    samples.setdefault(label + " block value bytes", []).append(size)
        for metric, values in sorted(samples.items()):
            print(
                f"{metric}: median {statistics.median(values):.2f}, range {min(values):.2f}–{max(values):.2f}"
            )
        connection.close()
    finally:
        host.terminate()
        host.wait(timeout=20)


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
