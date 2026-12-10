# /// script
# dependencies = ["websocket-client==1.9.0"]
# ///
"""Qualify a module via descriptor discovery, draft RPC, native importer and worker."""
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


here = Path(__file__).resolve().parent
sys.path.insert(0, str(here.parents[2] / "clients"))
from connections import open_service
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


def create_draft(call):
    descriptors = {d["kind"]: d for d in call("workflow/manage/list")["blocks"]}
    fields = {f["name"]: f["type"] for f in descriptors[kind]["configuration"]}
    assert fields == {"maximumBytes": "Int32", "allowEmpty": "Boolean"}
    def block(key, activity, text, **settings):
        routes = [dict(id=outcome, label=outcome, to="$finish") for outcome in descriptors[activity]["exits"]]
        return dict(id=key, title=key, kind=activity, text=text, routes=routes, **settings)
    entry = block("entry", "Text input", "Manifest")
    check = block("check", kind, "{{input}}", configuration={"maximumBytes": 20, "allowEmpty": True})
    reject = block("reject", "Set variable", "Rejected: {{input}}", op="set", variable="error")
    entry["routes"][0]["to"] = "check"
    next(r for r in check["routes"] if r["label"] == "Rejected")["to"] = "reject"
    design = dict(id="probe", title="probe", start="entry", rows=[entry, check, reject])
    saved = call("workflow/manage/save", id="probe", revision=0, design=design)
    assert not call("workflow/manage/check", id="probe", revision=saved["revision"])["errors"]
    return saved["revision"]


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
    try:
        with serve(state, "--unsupported"):
            raise AssertionError("Unsupported native contract was registered")
    except RuntimeError as error:
        assert "Unsupported native workflow contract DateTime" in str(error), error

with tempfile.TemporaryDirectory() as state:
    try:
        with serve(state, "--unsupported-attribute"):
            raise AssertionError("Unsupported validation attribute was ignored")
    except RuntimeError as error:
        assert "Unsupported native constraint on label: MinLengthAttribute" in str(error), error

with tempfile.TemporaryDirectory() as state:
    with serve(state, "--omit") as call:
        assert kind not in [b["kind"] for b in call("workflow/manage/list")["blocks"]]
    with serve(state, "--grant") as call:
        batch = next(
            d
            for d in call("workflow/manage/list")["blocks"]
            if d["kind"] == "Qualification.CountFindings"
        )["inputSchema"]
        assert "findings" in batch["required"] and "tags" not in batch["required"], (
            batch
        )
        assert (
            batch["properties"]["limit"]["minimum"] == 1
            and batch["properties"]["limit"]["maximum"] == 10
        ), batch
        assert batch["properties"]["findings"]["items"]["properties"]["severity"][
            "enum"
        ] == [0, 1], batch
        assert "null" in batch["properties"]["tags"]["type"], batch
        typed_kind = "Qualification.PositiveCount"
        descriptor = next(d for d in call("workflow/manage/list")["blocks"] if d["kind"] == typed_kind)
        assert descriptor["inputSchema"]["type"] == "integer" and descriptor["outputSchema"]["type"] == "boolean", descriptor
        typed = dict(id="positive",title="Is positive?",start="compare",data=dict(version=2,variables=[],result={"type":"boolean"}),
            rows=[dict(id="compare",title="Compare",kind=typed_kind,text="",value={"kind":"literal","value":1},
                routes=[dict(id="Done",label="Done",to="$finish")])])
        saved = call("workflow/manage/save",id="positive",revision=0,design=typed)
        call("workflow/manage/publish",id="positive",revision=saved["revision"])
        rid = call("run/submit",workflow="positive",idempotencyKey="positive-test")["runId"]
        for _ in range(200):
            final = call("run/get",runId=rid)
            if final["state"] not in ("running","queued"): break
            time.sleep(.05)
        assert final["result"] is True, final
        batch_graph = dict(
            id="limited-findings",
            title="Bounded findings",
            start="batch",
            data=dict(version=2, variables=[], result={"type": "string"}),
            rows=[
                dict(
                    id="batch",
                    title="Batch",
                    kind="Qualification.CountFindings",
                    text="",
                    value={
                        "kind": "literal",
                        "value": {
                            "limit": 1.0,
                            "findings": [
                                {"severity": 0, "message": "one"},
                                {"severity": 1, "message": "two"},
                            ],
                        },
                    },
                    routes=[
                        dict(
                            id="Done",
                            label="Done",
                            to="$finish",
                            **{"return": {"kind": "literal", "value": "accepted"}},
                        ),
                        dict(
                            id="failed",
                            label="Failed",
                            to="$finish",
                            **{
                                "return": {
                                    "kind": "reference",
                                    "source": "failure.batch.code",
                                }
                            },
                        ),
                    ],
                )
            ],
        )
        draft = call(
            "workflow/manage/save", id=batch_graph["id"], revision=0, design=batch_graph
        )
        call(
            "workflow/manage/publish", id=batch_graph["id"], revision=draft["revision"]
        )
        rid = call(
            "run/submit", workflow=batch_graph["id"], idempotencyKey="batch-failure"
        )["runId"]
        for _ in range(200):
            final = call("run/get", runId=rid)
            if final["state"] not in ("running", "queued"):
                break
            time.sleep(0.05)
        assert final["state"]=="completed" and final["result"]=="activity_failed",final
        revision = create_draft(call)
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
    print("Module discovery, typed configuration, restart, grant denial, draft test and published routing passed.")
