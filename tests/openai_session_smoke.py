# /// script
# requires-python = ">=3.10"
# dependencies = ["textual==8.2.8", "websocket-client==1.9.0"]
# ///
"""Exercise the real OpenAI SDK, service and TUI against a loopback Chat Completions server."""
import asyncio
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import sys
import tempfile
import threading
from unittest.mock import patch

from textual.widgets import Input, Select, Static

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "clients"))
from xin_tui import open_service
from client_fixture import LocalHost, XinApp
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


async def wait(pilot, check):
    for _ in range(100):
        await pilot.pause(.1)
        if check():
            return
    raise AssertionError("Timed out waiting for the TUI")


async def exercise(root, server):
    profile = root / "models.json"
    wire = dict(id="wire", provider=server.provider, model=server.model, workflows=["workspace-agent"], outputCap=400)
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
    binary = LocalHost().binary
    assert binary, "Publish Xin.Agent.AI for the native architecture first"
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
                    raise RuntimeError((root / "service.log").read_text()[-1500:])
                try:
                    probe = open_service(url, token)
                    probe.close()
                    break
                except (OSError, WebSocketBadStatusException):
                    await asyncio.sleep(.1)
            if phase == "reconfigure":
                ws = open_service(url, token)
                try:
                    submitted = request(ws, "run/submit", dict(sessionId=pinned_sid, input={"prompt":"test binding"}, idempotencyKey="changed"))
                    for _ in range(100):
                        run = request(ws, "run/get", {"runId":submitted["runId"]})
                        if run["state"] == "failed": break
                        await asyncio.sleep(.1)
                    assert run["state"] == "failed" and run["reason"] == "model_profile_changed"
                    assert request(ws, "usage/get", {"runId":run["runId"]})["calls"] == 0
                finally:
                    ws.close()
                continue
            with patch.dict(os.environ, XIN_PORT=str(port), XIN_RUNNER_TOKEN=token):
                app = XinApp()
                async with app.run_test(size=(100, 32)) as pilot:
                    await pilot.click("#connect")
                    await wait(pilot, lambda: app.ws and app.query_one("#workspace").display)
                    if phase == "start":
                        await pilot.click("#new")
                        app.screen.query_one("#workflow", Select).value = "workspace-agent"
                        await pilot.pause()
                        app.screen.query_one("#model", Select).value = "wire"
                        await pilot.click("#create")
                        await wait(pilot, lambda: app.session_id)
                        sid = app.session_id
                        other = open_service(url, env["XIN_OPERATOR_TOKEN"])
                        try:
                            for method, params in [("session/transcript", {}), ("session/attach", {"name":"private.txt","text":"hidden"})]:
                                try:
                                    request(other, method, {"sessionId":sid, **params})
                                except ValueError as error:
                                    assert "unknown_session" in str(error)
                                else:
                                    raise AssertionError("Cross-principal session access")
                        finally:
                            other.close()
                        note = root / "note.txt"
                        note.write_text("violet-47")
                        await pilot.click("#attach")
                        app.screen.query_one("#file-path", Input).value = str(note)
                        await pilot.click("#upload")
                        await wait(pilot, lambda: "Attached note.txt" in str(app.query_one("#status", Static).content))
                        await app.rpc("session/attach", sessionId=sid, name="note.txt", text="violet-47")
                        for filename, problem in [("note.txt","file_already_exists"), ("../outside","invalid_file_name")]:
                            try:
                                await app.rpc("session/attach", sessionId=sid, name=filename, text="changed")
                            except ValueError as error:
                                assert problem in str(error)
                            else:
                                raise AssertionError("Unexpected file write")
                        try:
                            await app.rpc("session/start", workflow="agent", modelProfile="wire")
                        except ValueError as error:
                            assert "model_profile_denied" in str(error)
                        else:
                            raise AssertionError("Workflow accepted an unauthorized model")
                    else:
                        await wait(pilot, lambda: app.session_id == sid and app.run_id)
                    field = app.query_one("#prompt", Input)
                    field.value = "Read note.txt" if phase == "start" else "Please recall the note"
                    field.focus()
                    await pilot.press("enter")
                    expected = "The file says violet-47." if phase == "start" else "I remember violet-47."
                    await wait(pilot, lambda: str(app.query_one("#result", Static).content) == expected)
                    drawer = app.query_one("#drawer")
                    assert not drawer.display
                    chat = app.query_one("#output").region
                    await pilot.click("#activity")
                    await pilot.pause(.3)
                    assert drawer.display and drawer.region.right == app.screen.size.width
                    assert app.query_one("#output").region == chat
                    path = str(app.query_one("#flow", Static).content)
                    assert "Run  completed" in path and "Model call  completed" in path
                    assert ("read_file  completed" in path) == (phase == "start")
                    await pilot.click("#view-events")
                    assert app.query_one("#events").display
                    await pilot.press("f4")
                    await pilot.pause(.3)
                    assert not drawer.display and app.query_one("#output").region == chat
                    assert f"{server.provider}/{server.model}" in str(app.query_one("#heading", Static).content)
                    usage = await app.rpc("usage/get", runId=app.run_id)
                    calls = 2 if phase == "start" else 1
                    assert (usage["calls"], usage["reportedInput"], usage["reportedOutput"], usage["unsettled"]) == (calls, calls*21, calls*6, 0)
                    turns = await app.rpc("session/transcript", sessionId=sid)
                    assert turns[0]["activity"].count("tool.started read_file") == 1
                    if phase == "resume":
                        pinned_sid = (await app.rpc("session/start", workflow="workspace-agent", modelProfile="wire"))["sessionId"]
                        assert len(turns) == 2 and "violet-47" in str(app.query_one("#history", Static).content)
                        field.value = "rate limit"
                        field.focus()
                        await pilot.press("enter")
                        await wait(pilot, lambda: "provider_rate_limited" in str(app.query_one("#result", Static).content))
                        assert (await app.rpc("usage/get", runId=app.run_id))["unsettled"] == 1
        finally:
            proc.terminate()
            proc.wait(timeout=15)
    # The launcher uses the same published host and keeps its operator credentials local.
    with patch.dict(os.environ, dict(env, XDG_STATE_HOME=str(root / "launcher")), clear=True):
        local = XinApp()
        async with local.run_test(size=(100, 32)) as pilot:
            await pilot.click("#configured")
            await wait(pilot, lambda: local.ws and local.query_one("#workspace").display)
            enabled = next(w for w in local.workflows if w["name"] == "workspace-agent")
            assert any(p["id"] == "wire" for p in enabled["modelProfiles"])
            await pilot.click("#new")
            local.screen.query_one("#workflow", Select).value = "confirm"
            await pilot.click("#create")
            await wait(pilot, lambda: local.session_id)
            prompt = local.query_one("#prompt", Input)
            prompt.value = "Wait for the operator"
            prompt.focus()
            await pilot.press("enter")
            await wait(pilot, lambda: local.decision)
            await pilot.pause()
            await pilot.click("#cancel")
            await wait(pilot, lambda: not local.active_run and "cancelled" in str(local.query_one("#heading", Static).content))
        assert local.configured_host.process.poll() is not None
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
                asyncio.run(exercise(root, server))
        finally:
            server.shutdown()
    print("OpenAI and Ollama session smoke passed: selection, read-only tool loop, restart, transcript, usage and rate limit.")
