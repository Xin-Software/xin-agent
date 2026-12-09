"""Exercise installed-mode configuration, protected credentials and named model bindings."""
import asyncio
import concurrent.futures
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.request import urlopen, Request
from urllib.error import HTTPError
from unittest.mock import patch
from textual.widgets import Button, Input, Select
from tui_smoke import XinApp, until

import websocket
from workflow_authoring import ROOT, request, row, route


class InferenceEndpoint(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def reply(self, body):
        data = json.dumps(body).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        assert self.path == "/v1/models"
        if self.headers.get("Authorization") == "Bearer rejected-key":
            self.send_error(401)
            return
        self.server.lookups += 1
        self.reply({"data": [{"id": "advertised"}]})

    def do_POST(self):
        data = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        assert self.path == "/v1/chat/completions"
        self.server.calls.append((data["model"], self.headers["Authorization"], data["max_completion_tokens"]))
        self.reply({"id": "completion", "object": "chat.completion", "created": 1, "model": data["model"],
                    "choices": [{"index": 0, "message": {"role": "assistant", "content": "success"}, "finish_reason": "stop"}],
                    "usage": {"prompt_tokens": 10, "completion_tokens": 2, "total_tokens": 12}})


async def editor_test(env, port):
    with patch.dict(os.environ, {**env, "XIN_LOCAL_URL": f"http://127.0.0.1:{port}", "XIN_LOCAL_EDITOR": "1", "XIN_RUNNER_TOKEN": ""}):
        app = XinApp()
        async with app.run_test(size=(120, 42)) as pilot:
            app.query_one("#connect", Button).press()
            await until(pilot, lambda: app.ws and app.query_one("#workspace").display)
            app.query_one("#manage", Button).press()
            await until(pilot, lambda: hasattr(app.screen, "descriptors"))
            editor = app.screen
            editor.query_one("#edit-catalog", Select).value = "two-models"
            await until(pilot, lambda: editor.design)
            editor.row = editor.design["rows"][1]
            editor.draw()
            assert editor.query_one("#edit-provider", Input).value == "first"
            editor.query_one("#edit-provider-choice", Select).value = "second"
            await until(pilot, lambda: editor.row["provider"] == "second")
            editor.query_one("#edit-discover", Button).press()
            await until(pilot, lambda: "available" in str(editor.query_one("#edit-state").content))
            editor.query_one("#edit-discovered", Select).value = "advertised"
            await until(pilot, lambda: editor.row["model"] == "advertised")
            editor.query_one("#edit-model-id", Input).value = "manually-entered"
            await until(pilot, lambda: editor.row["model"] == "manually-entered")


def exercise(root, endpoint):
    binary = ROOT / "src/Xin.Agent.AI/bin/Release/net10.0/Xin.Agent.AI"
    env = {k: v for k, v in os.environ.items() if not k.startswith(("XIN_", "XDG_"))}
    env.update(HOME=str(root), XDG_CONFIG_HOME=str(root / "cfg"), XDG_DATA_HOME=str(root / "data"))
    command = [str(binary), "--admin"]
    def cli(*args, secret=None, success=True):
        result = subprocess.run(command + list(args), env=env, input=secret, text=True, capture_output=True)
        assert (result.returncode == 0) == success, (args, result.stdout, result.stderr)
        return result.stdout

    old_env = root / "old.env"
    old_env.write_text("XIN_RUNNER_TOKEN=" + "r" * 40 + "\nXIN_OPERATOR_TOKEN=" + "o" * 40 +
                       "\nXIN_PROVIDER=fixture\nOPENAI_API_KEY=old-private-key\n")
    old_env.chmod(0o600)
    legacy_env = dict(env, XDG_CONFIG_HOME=str(root / "legacy-config"))
    for _ in range(2):
        subprocess.run(command + ["config", "migrate-env", str(old_env)], env=legacy_env, check=True, capture_output=True)
    imported = root / "legacy-config/xin-agent"
    assert json.loads((imported / "auth.json").read_text())["credentials"]["server.runner"] == "r" * 40
    assert "old-private-key" not in (imported / "config.toml").read_text()
    subprocess.run(command + ["config", "validate"], env=legacy_env, check=True, capture_output=True)
    cli("setup", "--non-interactive")
    directory = root / "cfg/xin-agent"
    config, auth = directory / "config.toml", directory / "auth.json"
    independent = ROOT / "tests/qualification/ModuleAuthoring/bin/Release/net10.0/ModuleAuthoring"
    config.write_text("schema_version=1\n[modules.manifest]\ngrant=true\n")
    subprocess.run([independent, "--admin", "config", "validate"], env=env, check=True, capture_output=True)
    cli("config", "validate", success=False)
    config.write_text("schema_version=1\n")
    # A real terminal lets setup take the interactive path with no model or credential.
    import pty
    master, slave = pty.openpty()
    try:
        wizard = subprocess.Popen(command + ["setup"], stdin=slave, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env)
        os.write(master, b"skip\n")
        output, errors = wizard.communicate(timeout=15)
        assert wizard.returncode == 0 and b"ollama" in output and b"openai" in output, errors
    finally:
        os.close(slave)
        os.close(master)
    assert str(config) in cli("config", "path")
    assert "modules.local_tools.network" in cli("config", "reference")
    config.write_text("# retained comment\nschema_version = 1\n")
    cli("config", "set", "server.port", "7334")
    assert "# retained comment" in config.read_text() and "7334" in cli("config", "get", "server.port")
    previous = config.read_bytes()
    cli("config", "set", "server.port", "0", success=False)
    assert config.read_bytes() == previous
    editor = root / "invalid-edit"
    editor.write_text('#!/bin/sh\nprintf "bad = [" >> "$1"\n')
    editor.chmod(0o700)
    env["EDITOR"] = str(editor)
    cli("config", "edit", success=False)
    draft, = directory.glob(".edit-*.toml")
    assert "bad = [" in draft.read_text() and config.read_bytes() == previous
    draft.write_bytes(previous)
    env["EDITOR"] = "/bin/true"
    cli("config", "edit", "--resume", draft.name)
    assert not draft.exists()
    endpoint_url = f"http://127.0.0.1:{endpoint.server_port}/v1/"
    for name in ("shared-one", "shared-two"):
        cli("provider", "add", name, "openai", endpoint_url, "shared")
    assert len(json.loads(cli("provider", "list", "--json"))) == 2
    assert "missing" in cli("provider", "test", "shared-one", success=False)
    cli("auth", "login", "shared-one", "--stdin", secret="rejected-key")
    assert "rejected" in cli("provider", "test", "shared-one", success=False)
    cli("auth", "login", "shared-one", "--stdin", secret="local-test-key")
    assert "reachable" in cli("provider", "test", "shared-two")
    assert "shared-two" in cli("auth", "logout", "shared-one", success=False)
    assert "reachable" in cli("provider", "test", "shared-two")
    cli("auth", "logout", "shared-one", "--yes")
    for name in ("shared-one", "shared-two"):
        cli("provider", "remove", name, "--yes")
    assert not json.loads(cli("provider", "list", "--json"))
    endpoint.lookups = 0
    config.write_text("schema_version = 1\n")
    original = auth.read_bytes()
    cli("setup", "--non-interactive")
    assert original == auth.read_bytes() and auth.stat().st_mode & 0o777 == 0o600
    config.write_text("schema_version = 2\n")
    findings = cli("doctor", success=False)
    assert "FAIL  Configuration" in findings and "PASS  Memory" in findings and "PASS  Credential store" in findings
    cli("config", "validate", success=False)
    config.write_text("schema_version = 1\n[server]\nportx=42\n")
    cli("config", "validate", success=False)
    config.write_text("schema_version = 1\n")
    auth.chmod(0o644)
    cli("config", "validate", success=False)
    auth.chmod(0o600)
    auth.rename(directory / "saved")
    auth.symlink_to(directory / "saved")
    cli("auth", "status", success=False)
    auth.unlink()
    (directory / "saved").rename(auth)
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        port = s.getsockname()[1]
    config.write_text(f'schema_version = 1\n[server]\nport=7332\n[access]\nrunner_grants=["provider/first"]\n[invocation]\nmax_depth=3\n[limits]\nmax_calls=5\n' + ''.join(
        f'[providers.{name}]\ntype="openai"\ncredential="{name}"\nbase_url="http://127.0.0.1:{endpoint.server_port}/v1"\n'
        for name in ["first", "second", "empty"]))
    with concurrent.futures.ThreadPoolExecutor() as pool:
        list(pool.map(lambda name: cli("auth", "login", name, "--stdin", secret="private-secret-" + name), ("first", "second")))
    assert "private-secret" not in cli("config", "show") + cli("auth", "status")
    env["XIN_PORT"] = "7333"
    proc = subprocess.Popen(command + ["run", "--port", str(port)], env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    try:
        for _ in range(200):
            if proc.poll() is not None: raise AssertionError(proc.stdout.read().decode())
            try:
                with urlopen(f"http://127.0.0.1:{port}/health/ready", timeout=0.3) as ready:
                    assert ready.headers["X-Xin-Pid"] == str(proc.pid)
                break
            except OSError:
                time.sleep(.05)
        else: raise AssertionError("service readiness timeout")
        assert not endpoint.calls and not endpoint.lookups
        keys = json.loads(auth.read_text())["credentials"]
        denied = Request(f"http://127.0.0.1:{port}/v1/models/second", headers={"Authorization": "Bearer " + keys["server.runner"]})
        try:
            urlopen(denied).close()
            raise AssertionError("runner discovered an ungranted connection")
        except HTTPError as error:
            assert error.code == 404
        ws = websocket.create_connection(f"ws://127.0.0.1:{port}/v1/ws", suppress_origin=True,
                                         header=["Authorization: Bearer " + keys["server.operator"]])
        def rpc(method, **params):
            return request(ws, method, params)
        rpc("initialize")
        assert rpc("models/list", provider="empty")["status"] == "authentication_required"
        for _ in range(2):
            assert rpc("models/list", provider="first")["models"][0]["id"] == "advertised"
        assert endpoint.lookups == 1
        def execute(name, allowed):
            graph = dict(id=name, title=name, start="prompt", rows=[
                row("prompt", "Text input", "Model?", [dict(route("done", "Done", "infer"), grants=allowed)]),
                dict(row("infer", "Inference", "{{input}}", [route("done", "Done", "agent")]), provider="first", model="{{prompt.answer}}", maxOutputTokens=42),
                dict(row("agent", "Agent", "{{input}}", [route("done", "Done", "$finish")]), provider="second", model="manual-other", maxOutputTokens=64)])
            draft = rpc("workflow/manage/save", id=name, revision=0, design=graph)
            assert not rpc("workflow/manage/check", id=name, revision=draft["revision"])["errors"]
            rpc("workflow/manage/publish", id=name, revision=draft["revision"])
            session = rpc("session/start", workflow=name)
            run = rpc("run/submit", sessionId=session["sessionId"], input={"prompt": "manual-first"}, idempotencyKey=name)["runId"]
            for _ in range(160):
                state = rpc("run/get", runId=run)
                if state["state"] in ("completed", "uncertain", "failed"):
                    return state, rpc("execution/trace", runId=run)
                time.sleep(.05)
            raise AssertionError(state)
        state, trace = execute("two-models", ["provider/first", "provider/second"])
        assert state["state"] == "completed", (state, trace)
        assert [e["type"] for e in trace].count("inference.bound") == 2
        assert endpoint.calls == [("manual-first", "Bearer private-secret-first", 42), ("manual-other", "Bearer private-secret-second", 64)]
        state, trace = execute("restricted", ["provider/first"])
        assert state["state"] == "failed" and len(endpoint.calls) == 3, (state, trace)
        assert "private-secret" not in json.dumps(trace)
        asyncio.run(editor_test(env, port))
        # Cross the per-host client-cache bound, then re-open the first evicted model.
        session = rpc("session/start", workflow="two-models")["sessionId"]
        def turn(key, model):
            rid = rpc("run/submit", sessionId=session, input={"prompt": model}, idempotencyKey=key)["runId"]
            for _ in range(200):
                state = rpc("run/get", runId=rid)
                if state["state"] not in ("queued", "running"):
                    return state
                time.sleep(.025)
            raise AssertionError(state)
        for n in range(34):
            assert turn(f"turn-{n}", f"manual-{n}")["state"] == "completed"
        assert turn("again", "manual-0")["state"] == "completed"
        for changed in (False, True):
            ws.close()
            proc.terminate()
            proc.wait(timeout=15)
            if changed:
                config.write_text(config.read_text().replace("127.0.0.1", "localhost"))
            else:
                cli("auth", "login", "first", "--stdin", secret="rotated-private-key")
            proc = subprocess.Popen(command + ["run", "--port", str(port)], env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            for _ in range(200):
                try:
                    with urlopen(f"http://127.0.0.1:{port}/health/ready", timeout=.3): pass
                    break
                except OSError:
                    time.sleep(.05)
            ws = websocket.create_connection(f"ws://127.0.0.1:{port}/v1/ws", suppress_origin=True,
                                             header=["Authorization: Bearer " + keys["server.operator"]])
            rpc("initialize")
            result = turn("changed-" + str(changed), "manual-0")
            if changed:
                assert result["state"] == "failed" and result["reason"] == "provider_binding_changed", result
            else:
                assert result["state"] == "completed" and endpoint.calls[-2][1] == "Bearer rotated-private-key"
        ws.close()
    finally:
        if "ws" in locals(): ws.close()
        proc.terminate()
        proc.wait(timeout=15)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as tmp, ThreadingHTTPServer(("127.0.0.1", 0), InferenceEndpoint) as server:
        server.lookups, server.calls = 0, []
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            exercise(Path(tmp), server)
        finally:
            server.shutdown()
    print("Administration, credential isolation, named model discovery, execution and grants passed.")
