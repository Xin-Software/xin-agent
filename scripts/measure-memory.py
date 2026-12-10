"""Linux Release-host benchmark. Writes one JSON summary and a dotnet-counters CSV."""

import argparse
import json
import os
import secrets
import socket
import subprocess
import sys
import tempfile
import threading
import time
import urllib.request
from contextlib import ExitStack
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


def snapshot(pid):
    directory = Path(f"/proc/{pid}")
    rollup = dict(
        line.split(":", 1)
        for line in (directory / "smaps_rollup").read_text().splitlines()[1:]
    )
    status = (directory / "status").read_text().splitlines()
    ticks = (directory / "stat").read_text().rsplit(")", 1)[1].split()
    return {
        "rss": int(rollup["Rss"].split()[0]),
        "pss": int(rollup["Pss"].split()[0]),
        "peak": int(
            next(line.split()[1] for line in status if line.startswith("VmHWM:"))
        ),
        "cpu": (int(ticks[11]) + int(ticks[12])) / os.sysconf("SC_CLK_TCK"),
    }


def populate_history(binary, state, count):
    # Use the qualification RPC client so publication exercises the production validation and import paths.
    sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tests"))
    from workflow_invocation import host, publish, text

    rows = [
        text(f"input{i}", f"input{i + 1}" if i < 7 else "$finish") for i in range(8)
    ]
    for row in rows:
        row["text"] = "Please review this item. " * 48
    revision = 0
    with host(state, binary.name == "Xin.Agent.AI", binary=binary) as api:
        for i in range(count):
            design = {
                "id": "historical",
                "title": f"Revision {i}",
                "start": "input0",
                "rows": rows,
            }
            revision = publish(api, design, revision)["revision"]


class CompletionHandler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_POST(self):
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if self.path != "/v1/chat/completions" or request["model"] != "offline":
            self.send_error(400)
            return
        data = json.dumps(
            {
                "id": "chatcmpl-benchmark",
                "object": "chat.completion",
                "created": 1,
                "model": "offline",
                "choices": [
                    {
                        "index": 0,
                        "finish_reason": "stop",
                        "message": {"role": "assistant", "content": "hello"},
                    }
                ],
                "usage": {
                    "prompt_tokens": 8,
                    "completion_tokens": 1,
                    "total_tokens": 9,
                },
            }
        ).encode()
        self.send_response(200)
        self.send_header("Content-type", "application/json")
        self.send_header("Content-length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)


def measure(args):
    binary = args.binary.resolve()
    ai = binary.name == "Xin.Agent.AI"
    token = secrets.token_hex(32)
    with (
        tempfile.TemporaryDirectory() as temp,
        socket.socket() as listener,
        ExitStack() as cleanup,
    ):
        root = Path(temp)
        listener.bind(("127.0.0.1", 0))
        port = listener.getsockname()[1]
        listener.close()
        env = {
            k: os.environ[k] for k in ("HOME", "PATH", "DOTNET_ROOT") if k in os.environ
        }
        env.update(
            XIN_PORT=str(port),
            XIN_STATE=str(root),
            XIN_OPERATOR_TOKEN=token,
            XIN_RUNNER_TOKEN=secrets.token_hex(32),
            XIN_EXAMPLE_WORKFLOWS="1",
            XIN_PROVIDER="fixture",
        )
        if args.tool_package:
            subprocess.run([binary, "--admin", "tools", "register", args.tool_package.resolve()], env=env, check=True, stdout=subprocess.DEVNULL)
        if args.simulator:
            if not ai:
                raise ValueError("--simulator requires the AI executable")
            server = cleanup.enter_context(
                ThreadingHTTPServer(("127.0.0.1", 0), CompletionHandler)
            )
            threading.Thread(target=server.serve_forever, daemon=True).start()
            cleanup.callback(server.shutdown)
            env.update(
                XIN_PROVIDER="ollama",
                XIN_MODEL="offline",
                XIN_OLLAMA_PORT=str(server.server_port),
            )
        if args.revisions:
            populate_history(binary, root, args.revisions)
        profiles = root / "models.json"
        profiles.write_text(
            json.dumps(
                [
                    {
                        "id": f"unused-{i}",
                        "provider": "openai",
                        "model": "offline",
                        "simulatorPort": 1,
                        "workflows": ["agent"],
                    }
                    for i in range(16)
                ]
            )
        )
        env["XIN_MODEL_PROFILES"] = str(profiles)

        def http(path, data=None):
            request = urllib.request.Request(
                f"http://127.0.0.1:{port}" + path,
                data=None if data is None else json.dumps(data).encode(),
                headers={
                    "Authorization": "Bearer " + token,
                    "Content-Type": "application/json",
                },
            )
            with urllib.request.urlopen(request, timeout=5) as response:
                body = response.read()
                return json.loads(body) if body else None

        started = time.monotonic()
        with (
            args.output.with_suffix(".log").open("w") as log,
            subprocess.Popen(
                [binary], env=env, cwd=temp, stdout=log, stderr=log
            ) as host,
        ):
            counters = None
            try:
                while True:
                    if host.poll() is not None or time.monotonic() - started > 60:
                        raise RuntimeError("Host startup failed; see benchmark log")
                    try:
                        http("/health/ready")
                        break
                    except OSError:
                        time.sleep(0.025)
                ready = time.monotonic()
                measurements = {
                    "startup": ready - started,
                    "ready": snapshot(host.pid),
                    "latency": {},
                    "workload": {},
                    "bytes": sum(
                        f.stat().st_size
                        for f in binary.parent.rglob("*")
                        if f.is_file()
                    ),
                }
                if not args.no_counters:
                    counters = subprocess.Popen(
                        [
                            args.counters,
                            "collect",
                            "-p",
                            str(host.pid),
                            "--refresh-interval",
                            "1",
                            "--counters",
                            r"EventCounters\System.Runtime[gc-heap-size,gc-committed,gen-0-gc-count,gen-1-gc-count,gen-2-gc-count]",
                            "-o",
                            str(args.output.with_suffix(".csv")),
                        ],
                        stdout=log,
                        stderr=log,
                    )
                for checkpoint in sorted({min(60, args.seconds), args.seconds}):
                    time.sleep(max(0, ready + checkpoint - time.monotonic()))
                    measurements[str(checkpoint)] = snapshot(host.pid)
                args.output.write_text(json.dumps(measurements, indent=2))
                if counters is not None and counters.poll() is not None:
                    raise RuntimeError("Runtime counter collector exited")

                def execute(workflow, key):
                    before = time.monotonic()
                    rid = http(
                        "/v1/runs",
                        {
                            "workflow": workflow,
                            "input": {"prompt": "hello"},
                            "idempotencyKey": key,
                        },
                    )["runId"]
                    while True:
                        state = http("/v1/runs/" + rid)["state"]
                        if state == "completed" or (
                            workflow == "confirm" and state == "suspended"
                        ):
                            assert state == (
                                "suspended" if workflow == "confirm" else "completed"
                            )
                            break
                        if (
                            state not in ("queued", "running", "resuming", "suspended")
                            or time.monotonic() - before > 30
                        ):
                            raise RuntimeError((workflow, state))
                        time.sleep(0.01)
                    return time.monotonic() - before

                for workflow in (
                    ["echo", "inference", "agent", "chain", "confirm"]
                    if ai
                    else ["echo", "confirm"]
                ):
                    measurements["latency"][workflow] = execute(workflow, workflow)
                    measurements["workload"][workflow] = snapshot(host.pid)
                time.sleep(2)
                measurements["suspended"] = snapshot(host.pid)
                if args.warm_runs:
                    measurements["warm_latency"] = {
                        workflow: [
                            execute(workflow, f"warm-{workflow}-{i}")
                            for i in range(args.warm_runs)
                        ]
                        for workflow in measurements["latency"]
                        if workflow != "confirm"
                    }
                args.output.write_text(json.dumps(measurements, indent=2))
            finally:
                host.terminate()
                try:
                    host.wait(timeout=15)
                except subprocess.TimeoutExpired:
                    host.kill()
                    host.wait()
                if counters is not None:
                    try:
                        counters.wait(timeout=8)
                    except subprocess.TimeoutExpired:
                        counters.terminate()
                        counters.wait(timeout=8)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("binary", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument(
        "--no-counters",
        action="store_true",
        help="Measure process residency without an attached runtime observer",
    )
    parser.add_argument("--tool-package", type=Path, help="Register a tool in the isolated benchmark state before starting the host.")
    parser.add_argument("--seconds", type=int, default=300)
    parser.add_argument(
        "--simulator",
        action="store_true",
        help="Use the real local Ollama HTTP adapter with synthetic loopback completions",
    )
    parser.add_argument(
        "--revisions",
        type=int,
        default=0,
        help="Prepublish this many historical revisions (requires websocket-client)",
    )
    parser.add_argument(
        "--warm-runs",
        type=int,
        default=0,
        help="Repeat completed workflows after the suspended sample",
    )
    parser.add_argument("--counters", default="dotnet-counters")
    measure(parser.parse_args())
