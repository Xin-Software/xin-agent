# /// script
# requires-python = ">=3.10"
# dependencies = ["websocket-client==1.9.0"]
# ///
"""Exercise the real OpenAI SDK, service and public RPC API against a loopback Chat Completions server."""
from contextlib import closing
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import secrets
import socket
import platform
import subprocess
import sys
import tempfile
import threading
import time

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "clients"))
from connections import open_service
from websocket import WebSocketBadStatusException
from xin import request


class Provider(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_POST(self):
        assert self.path == "/v1/chat/completions"
        ollama = self.server.provider == "ollama"
        assert self.headers["Authorization"] == ("Bearer ollama" if ollama else "Bearer offline-simulator")
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        assert body["model"] == self.server.model and body["max_completion_tokens"] == 400
        assert body.get("reasoning_effort") == (None if ollama else "none")
        history = body["messages"]
        self.server.history.append(history)
        tools = {tool["function"]["name"] for tool in body["tools"]}
        assert {"read_file", "list_files"} <= tools and "write_file" not in tools
        last = history[-1]
        status = 200
        finish = "stop"
        if last["role"] == "tool":
            assert last["tool_call_id"] == "call_read" and "violet-47" in str(last["content"])
            message = {"role": "assistant", "content": "The file says violet-47."}
        elif "recall" in str(last["content"]):
            assert any(m.get("tool_call_id") == "call_read" for m in history)
            assert any(m.get("content") == "The file says violet-47." for m in history)
            message = {"role": "assistant", "content": "I remember violet-47."}
        elif "rate limit" in str(last["content"]):
            status = 429
        else:
            finish = "tool_calls"
            message = {"role": "assistant", "tool_calls": [{"id": "call_read", "type": "function",
                       "function": {"name": "read_file", "arguments": '{"name":"note.txt"}'}}]}
        reply = ({"error": {"type": "rate_limit_error", "message": "Synthetic rate limit"}} if status != 200 else
                 {"id": "chatcmpl-test", "object": "chat.completion", "created": 1, "model": self.server.model,
                  "choices": [{"index": 0, "message": message, "finish_reason": finish}],
                  "usage": {"prompt_tokens": 21, "completion_tokens": 6, "total_tokens": 27}})
        data = json.dumps(reply).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)


def submit(ws, session, prompt):
    run_id = request(ws, "run/submit", dict(sessionId=session, input={"value": prompt},
                                          idempotencyKey=secrets.token_hex(16)))["runId"]
    for _ in range(150):
        run = request(ws, "run/get", {"runId": run_id})
        if run["state"] in ("completed", "failed", "uncertain", "interrupted", "cancelled"):
            return run
        time.sleep(.1)
    raise AssertionError(f"Run did not finish: {run_id}")


def expect_error(ws, method, params, reason):
    try:
        request(ws, method, params)
    except ValueError as error:
        assert reason in str(error), error
    else:
        raise AssertionError(f"{method} unexpectedly succeeded")


def exercise(root, server):
    profile = root / "models.json"
    wire = dict(id="wire", provider=server.provider, model=server.model, workflows=["wire-workspace"], outputCap=400)
    if server.provider == "openai":
        wire["simulatorPort"] = server.server_port
    profile.write_text(json.dumps([wire]))
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        port = listener.getsockname()[1]
    token = secrets.token_hex(32)
    env = {key: os.environ[key] for key in ("PATH","HOME","LANG","DOTNET_ROOT") if key in os.environ}
    env.update(XIN_EXAMPLE_WORKFLOWS="1", XIN_STATE=str(root), XIN_PORT=str(port), XIN_PROVIDER="fixture", XIN_WORKSPACE_TOOLS="read",
               XIN_MODEL_PROFILES=str(profile), XIN_RUNNER_TOKEN=token, XIN_OPERATOR_TOKEN=secrets.token_hex(32))
    if server.provider == "ollama":
        env["XIN_OLLAMA_PORT"] = str(server.server_port)
    url = f"ws://127.0.0.1:{port}/v1/ws"
    rid = {"x86_64": "linux-x64", "aarch64": "linux-arm64"}[platform.machine()]
    binary = Path(__file__).resolve().parents[1] / f"src/Xin.Agent.AI/bin/Release/net11.0/{rid}/publish/Xin.Agent.AI"
    for phase in ("start", "resume", "reconfigure"):
        if phase == "reconfigure":
            changed = json.loads(profile.read_text())
            changed[0]["outputCap"] = 399
            profile.write_text(json.dumps(changed))
        with (root / "service.log").open("a") as log:
            proc = subprocess.Popen([binary], cwd=root, env=env, stdout=log, stderr=log)
        try:
            for _ in range(150):
                if proc.poll() is not None:
                    raise RuntimeError((root / "service.log").read_text()[-8000:])
                try:
                    ws = open_service(url, token)
                    break
                except (OSError, WebSocketBadStatusException):
                    time.sleep(.1)
            else:
                raise TimeoutError("Server startup timed out")
            with closing(ws):
                if phase == "reconfigure":
                    run = submit(ws, pinned_sid, "test binding")
                    assert run["state"] == "failed" and run["reason"] == "model_profile_changed"
                    assert request(ws, "usage/get", {"runId":run["runId"]})["calls"] == 0
                    continue
                if phase == "start":
                    from workflow_invocation import publish, typed_graph, row, route, ref, ret
                    work=dict(row("agent","Managed Agent","",[route("done","Done","ret")]),model="wire",history=True,
                              tools=["read_file","list_files"],value=ref("ports.entry.done"))
                    with closing(open_service(url,env["XIN_OPERATOR_TOKEN"])) as admin:
                        publish(lambda method,**params:request(admin,method,params),typed_graph("wire-workspace",[work,ret("ret","ports.agent.done")]))
                    sid = request(ws, "session/start", dict(workflow="wire-workspace"))["sessionId"]
                    with closing(open_service(url, env["XIN_OPERATOR_TOKEN"])) as other:
                        for method, params in [("session/transcript", {}), ("session/attach", {"name":"private.txt","text":"hidden"})]:
                            expect_error(other, method, {"sessionId":sid, **params}, "unknown_session")
                    for _ in range(2):
                        request(ws, "session/attach", dict(sessionId=sid, name="note.txt", text="violet-47"))
                    for filename, reason in [("note.txt","file_already_exists"), ("../outside","invalid_file_name")]:
                        expect_error(ws, "session/attach", dict(sessionId=sid, name=filename, text="changed"), reason)
                    expect_error(ws, "session/start", dict(workflow="agent", modelProfile="wire"), "unexpected_field")
                run = submit(ws, sid, "Read note.txt" if phase == "start" else "Please recall the note")
                assert run["state"] == "completed", run
                assert run["result"] == ("The file says violet-47." if phase == "start" else "I remember violet-47.")
                usage = request(ws, "usage/get", {"runId":run["runId"]})
                calls = 2 if phase == "start" else 1
                assert (usage["calls"], usage["reportedInput"], usage["reportedOutput"], usage["unsettled"]) == (calls, calls*21, calls*6, 0)
                turns = request(ws, "session/transcript", {"sessionId":sid})
                assert turns[0]["activity"].count("tool.completed read_file") == 1
                if phase == "resume":
                    assert len(turns) == 2 and turns[0]["result"] == "The file says violet-47."
                    pinned_sid = sid
                    limited_sid = request(ws, "session/start", dict(workflow="wire-workspace"))["sessionId"]
                    limited = submit(ws, limited_sid, "rate limit")
                    assert limited["reason"] == "provider_rate_limited", limited
                    assert request(ws, "usage/get", {"runId":limited["runId"]})["unsettled"] == 1
        finally:
            proc.terminate()
            proc.wait(timeout=15)
    assert len(server.history) == 4


if __name__ == "__main__":
    with ThreadingHTTPServer(("127.0.0.1", 0), Provider) as server, tempfile.TemporaryDirectory() as directory:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            for provider, model in (("openai", "gpt-6-luna"), ("ollama", "local-model:latest")):
                root = Path(directory) / provider
                root.mkdir(mode=0o700)
                server.history = []
                server.provider, server.model = provider, model
                exercise(root, server)
        finally:
            server.shutdown()
    print("OpenAI and Ollama session smoke passed: selection, read-only tool loop, restart, transcript, usage and rate limit.")
