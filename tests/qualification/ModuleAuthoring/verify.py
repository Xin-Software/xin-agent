# /// script
# dependencies = ["textual==8.2.8", "websocket-client==1.9.0"]
# ///
"""Qualify a module via the production editor, draft RPC, native importer and worker."""
import asyncio
from contextlib import closing, contextmanager
import json
import os
from pathlib import Path
import secrets
import socket
import sqlite3
import subprocess
import sys
import tempfile
import time

from textual.app import App
from textual.widgets import Checkbox, Button, Input, Select, TextArea

here = Path(__file__).resolve().parent
sys.path.insert(0, str(here.parents[2] / "clients"))
from workflow_editor import WorkflowEditor
from xin_tui import open_service
from xin import request

kind = "Qualification.CheckManifest"


@contextmanager
def serve(state, *args):
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        port = listener.getsockname()[1]
    token = secrets.token_hex(32)
    env = {k: os.environ[k] for k in ("HOME", "PATH", "DOTNET_ROOT") if k in os.environ}
    env.update(XIN_OPERATOR_TOKEN=token, XIN_RUNNER_TOKEN=secrets.token_hex(32), XIN_PORT=str(port), XIN_STATE=state)
    with open(Path(state) / "host.log", "a") as log:
        process = subprocess.Popen([here / "bin/Debug/net10.0/ModuleAuthoring", *args], env=env, cwd=state, stdout=log, stderr=log)
    try:
        for _ in range(200):
            if process.poll() is not None:
                raise RuntimeError((Path(state) / "host.log").read_text())
            try:
                ws = open_service(f"ws://127.0.0.1:{port}/v1/ws", token)
                break
            except (OSError, ValueError):
                time.sleep(.05)
            except Exception as e:
                if getattr(e, "status_code", None) != 503:
                    raise
                time.sleep(.05)
        else:
            raise AssertionError("Host failed to become ready")
        try:
            yield lambda method, **body: request(ws, method, body)
        finally:
            ws.close()
    finally:
        process.terminate()
        process.wait(timeout=15)


async def edit(call):
    async def rpc(action, **params):
        return call("workflow/manage/" + action, **params)
    app = App()
    app.admin_ws = True
    async with app.run_test(size=(120, 44)) as pilot:
        editor = WorkflowEditor(rpc, True)
        await app.push_screen(editor)
        editor.query_one("#edit-id", Input).value = "probe"
        await editor.button("edit-create")
        for block in ("Text input", kind, "Set variable"):
            editor.query_one("#edit-kind", Select).value = block
            await editor.button("edit-append")
            if block == kind:
                editor.query_one("#edit-text", TextArea).text = "{{input}}"
                editor.query_one("#edit-configuration", Input).value = '{"maximumBytes":19,"allowEmpty":true}'
                await pilot.pause()
                assert await editor.flush()
                await editor.button("edit-properties")
                await pilot.pause()
                for index, field in enumerate(editor.descriptors[kind]["configuration"]):
                    widget = app.screen.query_one(f"#property-{index}")
                    if field["name"] == "maximumBytes":
                        assert isinstance(widget, Input) and widget.type == "integer" and widget.value == "19"
                        widget.value = "20"
                    else:
                        assert isinstance(widget, Checkbox) and widget.value is True
                app.screen.query_one("#apply-form", Button).press()
                await pilot.pause()
                assert editor.row["configuration"]["maximumBytes"] == 20
                assert await editor.flush()
        graph = editor.design
        first, check, reject = graph["rows"]
        check["routes"][1]["to"] = reject["id"]
        reject.update(variable="error", text="Rejected: {{input}}")
        editor.changed()
        assert await editor.flush()
        assert not (await rpc("check", id="probe", revision=editor.revision))["errors"]
        return editor.revision


def execute(call, sid, size, expected, state="completed"):
    prompt = json.dumps([{"name": "one", "bytes": size}])
    rid = call("run/submit", sessionId=sid, input={"prompt": prompt}, idempotencyKey=f"test-{sid}-{size}")["runId"]
    for _ in range(200):
        run = call("run/get", runId=rid)
        if run["state"] not in {"queued", "running"}:
            assert run["state"] == state and run["result"] == expected, (run, call("execution/trace", runId=rid))
            return
        time.sleep(.05)
    raise AssertionError("Workflow did not finish")


with tempfile.TemporaryDirectory() as state:
    with serve(state, "--omit") as call:
        assert kind not in [b["kind"] for b in call("workflow/manage/list")["blocks"]]
    with serve(state, "--grant") as call:
        revision = asyncio.run(edit(call))
    with serve(state) as call:
        errors = call("workflow/manage/check", id="probe", revision=revision)["errors"]
        assert any("grant unavailable" in e for e in errors), errors
    with serve(state, "--grant") as call:
        preview = call("workflow/manage/try", id="probe", revision=revision)
        execute(call, preview["sessionId"], 19, "Accepted 1 artifacts, 19 bytes")
        database = Path(state) / "xin.db"
        before_publish = Path(state) / "before-publication.db"
        with closing(sqlite3.connect(database)) as source, closing(sqlite3.connect(before_publish)) as snapshot:
            source.backup(snapshot)
        published = call("workflow/manage/publish", id="probe", revision=revision)
        body = json.loads((Path(state) / "workflows/probe.json").read_text())
        native = next(item for item in body["root"]["activities"] if item["type"] == kind)
        assert native["allowEmpty"] == {"typeName":"Boolean","expression":{"type":"Literal","value":True}}
    # Recreate the durable boundary after file replacement and before the application commit.
    # Elsa and the published file are current; the application ledger still holds the draft.
    with closing(sqlite3.connect(before_publish)) as snapshot, closing(sqlite3.connect(database)) as ledger:
        snapshot.backup(ledger)
    with serve(state, "--grant") as call:
        recovered = call("workflow/manage/get", id="probe")
        assert recovered["published"] == recovered["draft"]["basis"] == published["basis"]
        assert recovered["draft"]["revision"] > revision
        assert recovered["history"] == [published["basis"]]
        session = call("session/start", workflow="probe")
        execute(call, session["sessionId"], 21, "Rejected: Size limit exceeded")
        record = call("workflow/manage/get", id="probe")
        narrowed = record["design"]
        narrowed["id"] = "limited"
        narrowed["rows"][0]["routes"][0]["grants"] = []
        saved = call("workflow/manage/save", id="limited", revision=0, design=narrowed)
        preview = call("workflow/manage/try", id="limited", revision=saved["revision"])
        execute(call, preview["sessionId"], 19, None, state="failed")
        # A denied route cannot mutate the host catalog or the original session.
        execute(call, session["sessionId"], 18, "Accepted 1 artifacts, 18 bytes")
    with serve(state, "--omit") as call:
        assert "probe" not in [wf["name"] for wf in call("workflow/list")]
        try:
            call("run/submit", sessionId=session["sessionId"], input={"prompt": "[]"}, idempotencyKey="missing-module")
        except ValueError as error:
            assert "workflow_version_unavailable" in str(error)
        else:
            raise AssertionError("A pinned revision used an unavailable activity")
    print("Module discovery, editor configuration, restart, grant denial, draft test and published routing passed.")
