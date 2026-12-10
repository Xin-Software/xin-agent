"""Exercise registered tools through the installed CLI, Elsa, Agent Framework and public RPC."""

import base64
import json
import os
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import threading
import secrets
import sqlite3
import socket
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "clients"))
from connections import open_service
from xin import request

HOST = ROOT / "src/Xin.Agent.AI/bin/Debug/net10.0/Xin.Agent.AI"


class ContextFixture(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        self.server.messages.append(body["messages"])
        self.server.models = getattr(self.server, "models", []) + [body["model"]]
        if body.get("stream"):
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.end_headers()

            def chunk(delta, finish=None, usage=None):
                item = dict(
                    id="chatcmpl-live",
                    object="chat.completion.chunk",
                    created=1,
                    model=body["model"],
                    choices=[dict(index=0, delta=delta, finish_reason=finish)],
                )
                if usage:
                    item["usage"] = usage
                self.wfile.write(("data: " + json.dumps(item) + "\n\n").encode())
                self.wfile.flush()

            chunk(dict(role="assistant", content="Hello"))
            time.sleep(0.55)
            chunk(dict(content=" world"), "stop", dict(prompt_tokens=8, completion_tokens=2, total_tokens=10))
            self.wfile.write(b"data: [DONE]\n\n")
            return
        result = dict(
            id="chatcmpl-context",
            object="chat.completion",
            created=1,
            model=body["model"],
            choices=[dict(index=0, message=dict(role="assistant", content=json.dumps("routine" if "simple" in str(body["messages"][-1]["content"]) else "complex") if body["model"]=="classifier" else "Recorded"), finish_reason="stop")],
            usage=dict(prompt_tokens=300, completion_tokens=4, total_tokens=304),
        )
        if body["model"] == "ordinary-json":
            result["choices"][0]["message"]["content"] = json.dumps("[1,2]")
        if body["model"] in ("multiple-calls", "unselected-call"):
            result["choices"][0] = dict(index=0, finish_reason="tool_calls", message=dict(
                role="assistant", tool_calls=[dict(id=f"call-{n}", type="function", function=dict(
                    name="raw_tool" if body["model"] == "unselected-call" else body["tools"][0]["function"]["name"],
                    arguments='{"input":"sample"}')) for n in range(1, 3 if body["model"] == "multiple-calls" else 2)]))
        data = json.dumps(result).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)


def exercise(directory, live_model=None, simulator=None):
    env = {k: os.environ[k] for k in ("PATH", "HOME", "DOTNET_ROOT") if k in os.environ}
    env.update(
        XIN_STATE=str(directory / "state"), XDG_CONFIG_HOME=str(directory / "config"), XIN_PROVIDER="fixture"
    )

    def admin(*args):
        return subprocess.check_output([HOST, "--admin", *args], env=env, text=True)

    admin("setup", "--non-interactive")
    commands = directory / "commands.json"
    commands.write_text(
        json.dumps(
            [dict(name="count", executable="/usr/bin/wc", arguments=[], network="none", allowArguments=True)]
        )
    )
    env["XIN_COMMANDS"] = str(commands)
    config = directory / "config/xin-agent/config.toml"
    with config.open("a") as file:
        file.write(
            f'\n[providers.local]\ntype="ollama"\nbase_url="http://127.0.0.1:{11434 if live_model else simulator.server_port}"\n'
        )
        if live_model:
            file.write(
                "\n[limits]\nprovider_timeout_seconds=120\nmax_calls=16\nmax_tool_calls=32\nmax_input_tokens=262144\nmax_output_tokens=16384\nreuse_settled_reservations=true\n"
            )
        file.write(
            '\n[access]\nrunner_grants=["workspace/lab","tool/workspace_read","tool/workspace_patch"]\noperator_grants=["workflow/collection-review","workflow/echo-string","workflow/echo-int","workflow/echo-bool","workflow/echo-array","workflow/echo-null","workflow/echo-object","workflow/echo-legacy","tool/optional_summary","tool/invalid_review","workflow/review-with-approval","tool/review_summary","tool/review_changes", "tool/calculate_statistics", "tool/count_words", "model/default", "provider/local", "workflow/independent-review", "workflow/approval-wrapper", "tool/verify_workspace", "tool/workspace_read", "tool/workspace_list", "tool/workspace_search", "tool/workspace_create", "tool/workspace_patch", "workspace/lab", "workspace-write/lab", "tool/approved_wait", "tool/approved_count", "tool/log_output", "tool/package_echo", "tool/invalid_output", "tool/slow_tool", "tool/read_artifact", "tool/store_artifact", "tool/run_process", "process/count", "skill/development"]\n'
        )
    operator = secrets.token_hex(32)
    runner = secrets.token_hex(32)
    env.update(XIN_OPERATOR_TOKEN=operator, XIN_RUNNER_TOKEN=runner)
    admin("workspace", "create", "lab")
    workspace = directory / "state/environments/lab"
    shutil.copytree(
        ROOT / "examples/tool-platform/skills/development", directory / "state/skills/development"
    )
    shutil.copytree(ROOT / "examples/tool-platform/fixture", workspace, dirs_exist_ok=True)
    typed_examples = ROOT / "examples/typed-workflows"
    admin("types", "register", typed_examples / "review-result.json")
    admin("tools", "register", typed_examples / "review-tool")
    admin("tools", "register", typed_examples / "summary-tool")
    admin("tools", "register", typed_examples / "optional-summary-tool")
    invalid_review = directory / "invalid-review"
    shutil.copytree(typed_examples / "review-tool", invalid_review)
    manifest = invalid_review / "tool.toml"
    manifest.write_text(
        manifest.read_text().replace("review_changes", "invalid_review")
    )
    (invalid_review / "review.py").write_text("print('{}')")
    admin("tools","register",invalid_review)
    for name in ("calculate-statistics", "word-count", "verify-workspace"):
        admin("tools", "register", ROOT / "examples/tools" / name)

    def invalid(*args):
        rejection = subprocess.run([HOST, "--admin", *args], env=env, capture_output=True)
        assert rejection.returncode != 0, args

    spare = directory / "scratch-type.json"
    spare.write_text(json.dumps({"id":"Scratch", "description":"Temporary", "schema":{"type":"integer"}}))
    admin("types", "register", spare)
    invalid("types", "remove", "Scratch")
    admin("types", "retire", "Scratch")
    assert json.loads(admin("types", "remove", "Scratch"))["removed"] == "Scratch"
    assert any(ref.startswith("tool-snapshot:") for ref in json.loads(admin("types", "dependencies", "ReviewResult")))

    package = directory / "candidate"
    shutil.copytree(ROOT / "examples/tools/calculate-statistics", package)
    script = package / "calculate.py"
    sentinel = directory / "should-never-execute"
    script.write_text(f"open({str(sentinel)!r}, 'w').close()")
    manifest = package / "tool.toml"
    original = manifest.read_text()
    manifest.write_text(original.replace("calculate_statistics", "registration_probe"))
    admin("tools", "validate", package)
    admin("tools", "register", package)
    assert not sentinel.exists()
    script.write_text("raise RuntimeError('second revision')")
    invalid("tools", "register", package)
    admin("tools", "register", package, "--replace")
    admin("tools", "retire", "registration_probe")
    assert "registration_probe" not in admin("tools", "list")
    for bad in (
        original.replace("python3", "no_such_xin_interpreter"),
        original.replace("json-stdio", "unknown"),
        original.replace('type = "array"', 'type = "unknown"'),
        original.replace('network = "none"', 'network = "unrestricted"'),
    ):
        manifest.write_text(bad)
        invalid("tools", "validate", package)
    source = (ROOT / "examples/tools/word-count/tool.toml").read_text()
    for name, manifest in [
        ("approved_count", source.replace("[permissions]", "[permissions]\napproval=true")),
        (
            "log_output",
            source.replace('executable = "wc"', 'executable = "cat"').replace(
                'arguments = ["-w"]', "arguments = []"
            ),
        ),
    ]:
        folder = directory / name
        folder.mkdir()
        (folder / "tool.toml").write_text(manifest.replace("count_words", name))
        admin("tools", "register", folder)
    for name, body in [
        ("package_echo", "#!/bin/sh\nexec /usr/bin/cat\n"),
        ("invalid_output", "#!/bin/sh\nprintf 'unexpected'\n"),
        ("approved_wait", "#!/bin/sh\nprintf 'Working\\n'\nsleep 6\n"),
        ("slow_tool", "#!/bin/sh\nexec /usr/bin/sleep 8\n"),
    ]:
        folder = directory / name
        folder.mkdir()
        (folder / "entry").write_text(body)
        mag = (
            source.replace("count_words", name)
            .replace('executable = "wc"', 'executable = "./entry"')
            .replace('arguments = ["-w"]', "arguments = []\ntimeout_seconds = 1")
        )
        if name == "approved_wait":
            mag = mag.replace("timeout_seconds = 1", "timeout_seconds = 12").replace(
                "[permissions]", "[permissions]\napproval=true"
            )
        if name == "invalid_output":
            mag = (
                mag.replace('protocol = "command"', 'protocol = "json-stdio"')
                .replace('stdin_field = "text"', "")
                .replace("[input]", '[output]\ntype="number"\n\n[input]')
            )
        (folder / "tool.toml").write_text(mag)
        admin("tools", "register", folder)
        (folder / "entry").write_text("changed after registration")
    assert "external-process" in admin("tools", "show", "calculate_statistics")
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    url = f"ws://127.0.0.1:{port}/v1/ws"
    with (directory / "host.log").open("w") as log:
        proc = subprocess.Popen(
            [HOST, "--admin", "run", "--port", str(port)], env=env, stdout=log, stderr=log
        )
    try:
        for _ in range(180):
            if proc.poll() is not None:
                raise RuntimeError((directory / "host.log").read_text())
            try:
                ws = open_service(url, operator)
                break
            except OSError:
                time.sleep(0.1)
        else:
            raise AssertionError("Readiness timed out")

        def restart():
            nonlocal ws, proc
            ws.close()
            proc.kill()
            proc.wait(timeout=10)
            with (directory / "host.log").open("a") as log:
                proc = subprocess.Popen(
                    [HOST, "--admin", "run", "--port", str(port)],
                    env=env,
                    stdout=log,
                    stderr=log,
                )
            for _ in range(180):
                try:
                    ws = open_service(url, operator)
                    break
                except Exception:
                    if proc.poll() is not None:
                        raise RuntimeError((directory / "host.log").read_text())
                    time.sleep(0.05)
            else:
                raise AssertionError("Restart timed out")

        def rpc(method, **params):
            return request(ws, method, params)

        package_files = ROOT / "examples/tools/calculate-statistics"
        registration = dict(
            manifest=base64.b64encode((package_files / "tool.toml").read_bytes()).decode(),
            filename="calculate.py",
            implementation=base64.b64encode((package_files / "calculate.py").read_bytes()).decode(),
        )
        active = rpc("tool/register", **registration)
        assert active["id"] == "calculate_statistics" and active["restartRequired"] is False
        unprivileged = open_service(url, runner)
        try:
            try:
                request(unprivileged, "tool/register", registration)
            except ValueError as error:
                assert error.args[0]["message"] == "operator_required", error
            else:
                raise AssertionError("Runner registered a tool")
        finally:
            unprivileged.close()
        for change, expected in [
            (dict(filename="../calculate.py"), "implementation file"),
            (dict(implementation=base64.b64encode(bytes(65537)).decode()), "oversized"),
            (dict(implementation=base64.b64encode(b"changed revision").decode()), "name is in use"),
        ]:
            try:
                rpc("tool/register", **(registration | change))
            except ValueError as error:
                assert expected in error.args[0]["message"], error
            else:
                raise AssertionError("Invalid registration was accepted")

        test_env = dict(env, XIN_PORT=str(port))
        cli = subprocess.run(
            [HOST, "--admin", "tools", "test", "calculate_statistics", "--stdin"],
            input='{"values":[2,3,10]}',
            capture_output=True,
            text=True,
            env=test_env,
            timeout=30,
        )
        assert cli.returncode == 0 and json.loads(cli.stdout.splitlines()[-1]) == {"mean": 5, "median": 3}, (
            cli.stdout,
            cli.stderr,
        )
        info = rpc("workflow/manage/list")
        kind = next(b["kind"] for b in info["blocks"] if b["kind"].endswith("InvokeTool"))
        assert {"calculate_statistics", "count_words", "workspace_read"} <= {
            d["id"] for d in info["toolDescriptors"]
        }

        def execute(session, payload, connection=None):
            connection = connection or ws
            run = request(
                connection,
                "run/submit",
                dict(
                    sessionId=session,
                    input={"prompt": json.dumps(payload)},
                    idempotencyKey=secrets.token_hex(12),
                ),
            )["runId"]
            for _ in range(2400 if live_model else 200):
                result = request(connection, "run/get", {"runId": run})
                if result["state"] not in ("running", "queued"):
                    return result
                time.sleep(0.05)
            raise AssertionError("Run did not complete")

        review = json.loads((typed_examples / "review-workflow.json").read_text())
        # A package keeps its resolved output when the active global alias changes.
        revised = rpc("type/register", id="ReviewResult", description="A later revision", schema={"type":"string"})
        assert revised["revision"] == 2
        review["data"]["result"]["$ref"] = "global:ReviewResult@1"
        def publish_typed(graph):
            key = graph["id"]
            revision = rpc("workflow/manage/save", id=key, revision=0, design=graph)["revision"]
            errors = rpc("workflow/manage/check", id=key, revision=revision)["errors"]
            assert not errors, errors
            rpc("workflow/manage/publish", id=key, revision=revision)

        publish_typed(review)
        optional_tool = json.loads(
            (typed_examples / "optional-tool-summary.json").read_text()
        )
        publish_typed(optional_tool)
        for prompt, expected in [("present", "present"), (".", "No summary available")]:
            rid = rpc(
                "run/submit",
                workflow=optional_tool["id"],
                input={"prompt": prompt},
                idempotencyKey="optional-" + prompt,
            )["runId"]
            for _ in range(240):
                record = rpc("run/get", runId=rid)
                if record["state"] not in ("queued", "running"):
                    break
                time.sleep(0.05)
            assert record["result"] == expected, record
        first = rpc(
            "type/register", id="Leaf", description="Leaf", schema={"type": "integer"}
        )
        middle = rpc(
            "type/register",
            id="Middle",
            description="Middle",
            schema={"type": "array", "items": {"$ref": "global:Leaf"}},
        )
        outer = rpc(
            "type/register",
            id="Outer",
            description="Outer",
            schema={"$ref": "global:Middle"},
        )
        assert set(outer["dependencies"]) == {"global:Leaf@1", "global:Middle@1"}
        rpc("type/register", id="Leaf", description="Leaf", schema={"type": "boolean"})
        middle2 = rpc(
            "type/register",
            id="Middle",
            description="Middle",
            schema={"type": "array", "items": {"$ref": "global:Leaf"}},
        )
        assert (
            middle2["revision"] == 2 and middle2["schema"]["items"]["type"] == "boolean"
        )
        rpc("type/retire", id="Middle")
        old = rpc(
            "type/validate",
            id="Clone",
            description="Old contract",
            schema={"$ref": "global:Middle@1"},
        )
        assert old["schema"] == outer["schema"] and old["dependencies"] == outer["dependencies"]
        consumers = rpc("type/dependencies", id="ReviewResult")
        assert any(item.startswith("workflow:" + review["id"] + "@") for item in consumers), consumers
        assert any(item.startswith("tool-snapshot:") for item in consumers), consumers

        reviewed = execute(rpc("session/start", workflow=review["id"])["sessionId"], "sample")
        assert reviewed["result"] == {"accepted": True, "summary": '"sample"', "findings": []}, reviewed
        if not live_model:
            legacy = json.loads((typed_examples / "legacy-review.json").read_text())
            publish_typed(legacy)
            sid = rpc("session/start",workflow=legacy["id"])["sessionId"]
            assert json.loads(execute(sid,{"description":"legacy"})["result"])["summary"] == "legacy"
            review = json.loads((typed_examples / "agent-review.json").read_text())
            publish_typed(review)
            reviewed = execute(rpc("session/start", workflow=review["id"])["sessionId"], {"description":"agent review"})
            assert reviewed["result"] == {"accepted":True, "summary":"agent review", "findings":[]}, reviewed

        composition = json.loads((typed_examples / "compose-reviews.json").read_text())
        publish_typed(composition)
        summary = execute(rpc("session/start",workflow=composition["id"])["sessionId"], "composed")
        assert summary["result"] == '"composed"', summary
        composition["id"] = "incompatible-composition"
        composition["rows"][-1]["value"]["source"] = "review.summary"
        revision = rpc("workflow/manage/save",id=composition["id"],revision=0,design=composition)["revision"]
        assert any("incompatible" in e for e in rpc("workflow/manage/check",id=composition["id"],revision=revision)["errors"])
        if not live_model:
            child = json.loads((typed_examples / "optional-approval.json").read_text())
            publish_typed(child)
            parent = json.loads((typed_examples / "approval-agent.json").read_text())
            pinned = rpc("workflow/manage/get", id=child["id"])["published"]
            parent["rows"][-1]["tools"] = ["workflow:"+child["id"]+"@"+pinned]
            publish_typed(parent)
            collection = json.loads((typed_examples / "collection-review.json").read_text())
            publish_typed(collection)
            multi = json.loads((typed_examples / "governed-reviews.json").read_text())
            agent = multi["rows"][-1]
            pins = {key: key.split("@")[0] + "@" + rpc("workflow/manage/get", id=key.split(":")[1].split("@")[0])["published"] for key in agent["tools"]}
            agent["tools"] = list(pins.values())
            agent["toolArguments"] = {pins[key]: args for key, args in agent["toolArguments"].items()}
            invalid = json.loads(json.dumps(multi))
            invalid["id"] = "invalid-owned-argument"
            invalid["rows"][-1]["toolArguments"][agent["tools"][1]]["collection"] = {"kind":"literal","value":42}
            saved = rpc("workflow/manage/save", id=invalid["id"], revision=0, design=invalid)
            assert any("collection" in error for error in rpc("workflow/manage/check", id=invalid["id"], revision=saved["revision"])["errors"])
            both = json.loads(json.dumps(multi))
            both["id"] = "both-review-wrappers"
            both["data"]["variables"][0]["initialValue"] = False
            publish_typed(both)
            observed = execute(rpc("session/start", workflow=both["id"])["sessionId"], "proposal")
            from workflow_invocation import finish
            assert finish(rpc, observed["runId"])["result"]["accepted"] is True
            trace = rpc("execution/trace", runId=observed["runId"])
            attempt = next(e["payload"]["attemptId"] for e in trace if e["type"] == "inference.started")
            functions = {part["text"]: part["data"]["parameters"] for part in rpc(
                "execution/model-prompt", runId=observed["runId"], attemptId=attempt) if part["role"] == "tool definition"}
            assert functions.keys() == {child["id"], collection["id"]}
            assert all(set(f["properties"]) == set(f["required"]) == {"description"} for f in functions.values())
            # Restrict this visit to the second wrapper. Only that wrapper binds collection.
            agent["inferenceSettings"] = {"tools": {"kind": "literal", "value": agent["tools"][1:]}}
            publish_typed(multi)
            session = rpc("session/start",workflow=multi["id"])["sessionId"]
            rid = rpc("run/submit",sessionId=session,input={"prompt":"approval"},idempotencyKey="typed-agent-approval")["runId"]
            for _ in range(240):
                pending = [q for q in rpc("interaction/list",runId=rid) if q["state"]=="pending"]
                if pending: break
                time.sleep(.05)
            assert pending, rpc("execution/trace",runId=rid)
            assert pending[0]["authority"]=="operator"
            assert "Review approval in engineering?" in json.dumps(pending[0]), pending[0]
            child_edge, = rpc("execution/children", runId=rid)
            assert child_edge["binding"] == agent["tools"][1]
            attempt = next(event["payload"]["attemptId"] for event in rpc("execution/trace", runId=rid)
                           if event["type"] == "inference.started")
            declarations = [part for part in rpc("execution/model-prompt", runId=rid, attemptId=attempt)
                            if part["role"] == "tool definition"]
            declaration, = declarations
            assert declaration["text"] == collection["id"]
            projected = declaration["data"]["parameters"]
            assert set(projected["properties"]) == set(projected["required"]) == {"description"}
            restart()
            assert rpc("interaction/list",runId=rid)[0] == pending[0]
            rpc("interaction/respond",interactionId=pending[0]["interactionId"],response="approve",expectedRevision=1,idempotencyKey="approve")
            for _ in range(240):
                receipt=rpc("run/get",runId=rid)
                if receipt["state"] in ("completed","failed","uncertain"): break
                time.sleep(.05)
            assert receipt["result"] == {"accepted":True,"summary":"engineering: approval","findings":[]}, (receipt,rpc("execution/trace",runId=rid))

            recovered_edge, = rpc("execution/children", runId=rid)
            assert (recovered_edge["child"], recovered_edge["binding"], recovered_edge["key"]) == (
                child_edge["child"], child_edge["binding"], child_edge["key"])
            effects = rpc("execution/trace", runId=child_edge["child"])
            assert sum(e["type"] == "tool.completed" for e in effects) == 1
            spoof = json.loads(json.dumps(multi))
            spoof["id"] = "reject-collection-override"
            spoof["rows"][-1]["value"] = {"kind":"literal","value":json.dumps({"description":"proposal","collection":"other"})}
            publish_typed(spoof)
            refused = execute(rpc("session/start", workflow=spoof["id"])["sessionId"], "override")
            assert refused["state"] == "failed" and not rpc("execution/children", runId=refused["runId"])
            bypass = json.loads(json.dumps(parent))
            bypass["id"] = "approval-optional-off"
            bypass["data"]["variables"][0]["initialValue"] = False
            publish_typed(bypass)
            sid = rpc("session/start", workflow=bypass["id"])["sessionId"]
            rid = rpc(
                "run/submit",
                sessionId=sid,
                input={"prompt": "optional"},
                idempotencyKey="policy-off",
            )["runId"]
            for _ in range(240):
                receipt = rpc("run/get", runId=rid)
                if receipt["state"] in ("completed", "failed", "uncertain"):
                    break
                time.sleep(0.05)
            assert (
                not rpc("interaction/list", runId=rid)
                and receipt["result"]["summary"] == "optional"
            ), receipt
            # The fixture model attempts to supply a field owned by the workflow.
            parent["id"] = "reject-policy-override"
            parent["rows"][-1]["value"] = {
                "kind": "literal",
                "value": json.dumps({"description": "spoof", "requireApproval": False}),
            }
            publish_typed(parent)
            denied = execute(
                rpc("session/start", workflow=parent["id"])["sessionId"], "operation"
            )
            assert denied["state"] == "failed" and not rpc(
                "interaction/list", runId=denied["runId"]
            ), denied
            assert not any(e["type"]=="tool.started" for e in rpc("execution/trace",runId=denied["runId"]))
        for name, tool, payload, agent in [
            ("calculation", "calculate_statistics", {"values": [2, 3, 10]}, False),
            ("agent-calculation", "calculate_statistics", {"values": [2, 3, 10]}, True),
            ("word-count", "count_words", {"text": "one two three"}, False),
        ]:
            activity = dict(
                id="work",
                title="Calculate",
                text="{{input}}",
                kind="Agent" if agent else kind,
                routes=[dict(id="done" if agent else "Done", label="Done", to="$finish")],
            )
            if agent:
                activity.update(tools=[tool], model="default")
                if live_model:
                    activity.update(
                        provider="local",
                        model=live_model,
                        maxOutputTokens=512,
                        text="Use calculate_statistics with the input below. Report the mean and median. {{input}}",
                    )
            else:
                activity["configuration"] = {"tool": tool}
            entry = dict(
                id="ask",
                title="Input",
                kind="Text input",
                text="Enter data",
                routes=[dict(id="done", label="Done", to="work")],
            )
            design = dict(id=name, title=name, start="ask", rows=[entry, activity])
            revision = rpc("workflow/manage/save", id=name, revision=0, design=design)["revision"]
            assert not (errors := rpc("workflow/manage/check", id=name, revision=revision)["errors"]), errors
            rpc("workflow/manage/publish", id=name, revision=revision)
            result = execute(rpc("session/start", workflow=name)["sessionId"], payload)
            assert result["state"] == "completed", (result, rpc("execution/trace", runId=result["runId"]))
            if live_model and agent:
                trace = rpc("execution/trace", runId=result["runId"])
                assert any(
                    e["type"] == "tool.completed" and e["payload"].get("tool") == tool for e in trace
                ), trace
                print(
                    json.dumps(
                        {
                            "model": live_model,
                            "result": result["result"],
                            "usage": rpc("usage/get", runId=result["runId"]),
                        },
                        indent=2,
                    )
                )
                continue
            value = json.loads(result["result"])
            if tool == "count_words":
                assert value["exitCode"] == 0 and value["stdout"].strip() == "3", value
            else:
                assert value == {"mean": 5, "median": 3}, value
            if name == "calculation":
                other = open_service(url, runner)
                try:
                    denied = execute(
                        request(other, "session/start", {"workflow": name})["sessionId"], payload, other
                    )
                    assert denied["state"] == "failed", denied
                finally:
                    other.close()

        def test_tool(name, arguments, workspace_id="lab"):
            session = rpc("workflow/manage/tool-test-session", tool=name, workspaceId=workspace_id)
            assert session["workspaceId"] == workspace_id
            return execute(session["sessionId"], arguments)

        if not live_model:
            failed = test_tool("invalid_review", {"description": "invalid result"})
            assert failed["state"] == "failed", failed
            for caller in (
                "typed-direct",
                "historical-direct",
                "typed-agent",
                "historical-agent",
            ):
                graph = json.loads((typed_examples / "recover-review.json").read_text())
                graph["id"] = caller
                row = graph["rows"][1]
                row["configuration"]["tool"] = "invalid_review"
                if caller == "typed-direct":
                    row["routes"][1]["return"]["value"] += " {{failure.review.message}}"
                if caller.endswith("agent"):
                    row.update(
                        kind="Agent",
                        model="default",
                        tools=["invalid_review"],
                        value={"kind": "reference", "source": "request"},
                    )
                    row.pop("configuration")
                    row["routes"] = [dict(id="done", label="Done", to="$finish")]
                if caller.startswith("historical"):
                    del graph["data"]
                    row.pop("value")
                    row["text"] = "{{input}}"
                    row["routes"] = [
                        dict(
                            id="done" if caller.endswith("agent") else "Done",
                            label="Done",
                            to="$finish",
                        )
                    ]
                publish_typed(graph)
                failed = execute(
                    rpc("session/start", workflow=caller)["sessionId"],
                    {"description": "invalid result"},
                )
                trace = rpc("execution/trace", runId=failed["runId"])
                assert any(e["type"] == "tool.failed" for e in trace) and not any(
                    e["type"] == "tool.completed" for e in trace
                ), (caller, trace)
                if caller == "typed-direct":
                    assert (
                        failed["state"] == "completed"
                        and failed["result"] == "Review failed at review (contract_invalid). The tool returned a value incompatible with its output contract."
                    ), failed
        if not live_model:
            cases = [
                ("string", {"type": "string"}, '[1,"2"]'),
                ("int", {"type": "integer"}, 42),
                ("bool", {"type": "boolean"}, False),
                ("null", {"type": ["integer", "null"]}, None),
                ("array", {"type": "array", "items": {"type": "integer"}}, [1, 2]),
                (
                    "object",
                    {
                        "type": "object",
                        "properties": {"input": {"type": "string"}},
                        "required": ["input"],
                        "additionalProperties": False,
                    },
                    {"input": "{json}"},
                ),
                ("legacy", {"type": "string"}, '["legacy"]'),
            ]
            for suffix, schema, value in cases:
                logical = {"type": "schema", "contract": schema}
                child = dict(
                    id="echo-" + suffix,
                    title="Echo " + suffix,
                    start="echo",
                    data={
                        "version": 2,
                        "variables": [dict(name="v", scope="run", schema=schema)],
                        "result": schema,
                    },
                    callable=dict(
                        description="Return the argument unchanged",
                        grants=[],
                        input=logical,
                        output=logical,
                    ),
                    rows=[
                        dict(
                            id="echo",
                            title="Echo",
                            kind="Set variable",
                            text="",
                            variable="v",
                            op="set",
                            value={"kind": "reference", "source": "input"},
                            routes=[dict(id="done", label="Done", to="$finish")],
                        )
                    ],
                )
                if suffix == "legacy":
                    child.pop("data")
                    child["callable"].update(input=schema, output=schema)
                    child["rows"] = [
                        dict(
                            id="echo",
                            title="Echo",
                            kind="Text input",
                            text="Input",
                            routes=[dict(id="done", label="Done", to="$finish")],
                        )
                    ]
                publish_typed(child)
                target = (
                    "workflow:"
                    + child["id"]
                    + "@"
                    + rpc("workflow/manage/get", id=child["id"])["published"]
                )
                envelope = value if suffix == "object" else {"input": value}
                caller = dict(
                    id="call-" + suffix,
                    title="Invoke " + suffix,
                    start="invoke",
                    data=dict(version=2, variables=[], result=schema),
                    rows=[
                        dict(
                            id="invoke",
                            kind=kind,
                            title="Invoke",
                            configuration={"tool": target},
                            text="",
                            value={"kind": "literal", "value": envelope},
                            routes=[dict(id="Done", label="Done", to="$finish")],
                        )
                    ],
                )
                publish_typed(caller)
                rid = rpc(
                    "run/submit",
                    workflow=caller["id"],
                    idempotencyKey="roundtrip-" + suffix,
                )["runId"]
                for _ in range(240):
                    result = rpc("run/get", runId=rid)
                    if result["state"] in ("completed", "failed", "uncertain"):
                        break
                    time.sleep(0.05)
                assert (
                    result["state"] == "completed"
                    and type(result["result"]) is type(value)
                    and result["result"] == value
                ), (suffix, result)
                infer = dict(id="infer-" + suffix, title="Single-turn callable", start="infer",
                    data=dict(version=2, variables=[], result=schema), rows=[dict(id="infer",
                    title="Infer", kind="Inference", text="", tools=[target], model="default",
                    value={"kind":"literal", "value":value if suffix in ("string", "legacy") else value["input"] if suffix == "object" else json.dumps(envelope)},
                    routes=[dict(id="done", label="Done", to="$finish")])])
                if suffix != "string":
                    infer["rows"][0]["responseSchema"] = schema
                publish_typed(infer)
                rid = rpc("run/submit", workflow=infer["id"], idempotencyKey="infer-roundtrip-" + suffix)["runId"]
                result = finish(rpc, rid)
                assert type(result["result"]) is type(value) and result["result"] == value, (suffix, result)
                if suffix == "string" and simulator is not None:
                    for model, expected in [("ordinary-text", "Recorded"), ("ordinary-json", "[1,2]"), ("multiple-calls", "failed"), ("unselected-call", "failed")]:
                        probe = json.loads(json.dumps(infer))
                        probe["id"] = model
                        node = probe["rows"][0]
                        node.update(provider="local", model=model)
                        if model == "ordinary-json":
                            node["responseSchema"] = {"type":"string"}
                        node["routes"].append(dict(id="failed", label="Failed", to="$finish",
                            **{"return":{"kind":"literal","value":"failed"}}))
                        publish_typed(probe)
                        rid = rpc("run/submit", workflow=model, idempotencyKey=model)["runId"]
                        assert finish(rpc, rid)["result"] == expected
                        assert not rpc("execution/children", runId=rid)
                        assert simulator.models[-1] == model
                if suffix == "object":
                    invalid = json.loads(json.dumps(infer))
                    invalid["id"] = "incompatible-inference"
                    invalid["rows"][0]["responseSchema"] = invalid["data"]["result"] = {"type": "boolean"}
                    revision = rpc("workflow/manage/save", id=invalid["id"], revision=0, design=invalid)["revision"]
                    assert any("incompatible with the Inference" in issue for issue in rpc(
                        "workflow/manage/check", id=invalid["id"], revision=revision)["errors"])
                if suffix in ("string", "int"):
                    old = dict(
                        id="old-agent-" + suffix,
                        title="Legacy Agent",
                        start="ask",
                        rows=[
                            dict(
                                id="ask",
                                title="Input",
                                kind="Text input",
                                text="Input",
                                routes=[dict(id="done", label="Done", to="work")],
                            ),
                            dict(
                                id="work",
                                title="Agent",
                                kind="Agent",
                                model="default",
                                tools=[target],
                                text="{{input}}",
                                routes=[dict(id="done", label="Done", to="$finish")],
                            ),
                        ],
                    )
                    publish_typed(old)
                    rid = rpc(
                        "run/submit",
                        workflow=old["id"],
                        idempotencyKey="legacy-" + suffix,
                        input={
                            "prompt": value
                            if suffix == "string"
                            else json.dumps(envelope)
                        },
                    )["runId"]
                    for _ in range(240):
                        result = rpc("run/get", runId=rid)
                        if result["state"] in ("completed", "failed", "uncertain"):
                            break
                        time.sleep(0.05)
                    assert result["state"]=="completed" and result["result"]==str(value),(suffix,result)
        if simulator is not None:
            selection = json.loads((typed_examples / "dynamic-model.json").read_text())
            selection["rows"][1]["responseSchema"] = {
                "type": "string",
                "enum": ["routine", "complex"],
            }
            publish_typed(selection)
            session = rpc("session/start", workflow=selection["id"])["sessionId"]
            resolved = execute(session, "classify")
            assert resolved["result"] == "Recorded", resolved
            assert simulator.models[-2:] == ["classifier", "deep-model"], (
                simulator.models[-2:]
            )
            assert execute(session, "simple task")["result"] == "Recorded"
            assert simulator.models[-2:] == ["classifier", "fast-model"]
            # Dynamic identifiers are rechecked using the runner identity before HTTP dispatch.
            only_agent = json.loads(json.dumps(selection))
            only_agent.update(
                id="dynamic-denied",
                start="task",
                rows=[only_agent["rows"][0], only_agent["rows"][-1]],
            )
            only_agent["rows"][0]["routes"][0]["to"] = "answer"
            only_agent["data"]["variables"][1]["initialValue"] = "fast-model"
            publish_typed(only_agent)
            connection = open_service(url, runner)
            try:
                sid = request(
                    connection, "session/start", {"workflow": only_agent["id"]}
                )["sessionId"]
                count = len(simulator.models)
                assert execute(sid, "denied", connection)["state"] == "failed"
                assert len(simulator.models) == count
            finally:
                connection.close()
            only_agent["id"] = "dynamic-unavailable"
            only_agent["data"]["variables"][0]["initialValue"] = "missing-provider"
            publish_typed(only_agent)
            sid = rpc("session/start", workflow=only_agent["id"])["sessionId"]
            count = len(simulator.models)
            assert (
                execute(sid, "missing")["state"] == "failed"
                and len(simulator.models) == count
            )
            only_agent["data"]["variables"][0]["initialValue"] = "local"
            for setting, value in [
                ("reasoningEffort", "high"),
                ("maxOutputTokens", 16384),
            ]:
                rejected = json.loads(json.dumps(only_agent))
                rejected["id"] = "dynamic-reject-" + setting
                rejected["rows"][-1]["inferenceSettings"][setting] = {
                    "kind": "literal",
                    "value": value,
                }
                publish_typed(rejected)
                denied = execute(
                    rpc("session/start", workflow=rejected["id"])["sessionId"],
                    "out of budget or unsupported",
                )
                assert denied["state"] == "failed" and len(simulator.models) == count, (
                    setting,
                    denied,
                )
            for name, literal in [
                ("temperature", 3),
                ("reasoningEffort", "unknown"),
                ("maxOutputTokens", 0),
                ("contextBytes", 32),
            ]:
                broken = json.loads(json.dumps(only_agent))
                broken["id"] = "invalid-setting-" + name
                broken["rows"][-1]["inferenceSettings"][name] = {
                    "kind": "literal",
                    "value": literal,
                }
                saved = rpc(
                    "workflow/manage/save", id=broken["id"], revision=0, design=broken
                )
                assert rpc("workflow/manage/check",id=broken["id"],revision=saved["revision"])["errors"]
            entry = dict(
                id="entry",
                title="Input",
                kind="Text input",
                text="Prompt",
                routes=[dict(id="done", label="Done", to="stream")],
            )
            stream_row = dict(
                id="stream",
                title="Streaming reply",
                kind="Inference",
                provider="local",
                model="fixture",
                streamResponse=True,
                text="{{input}}",
                routes=[dict(id="done", label="Done", to="$finish")],
            )
            design = dict(id="stream-check", title="Live output", start="entry", rows=[entry, stream_row])
            saved = rpc("workflow/manage/save", id=design["id"], revision=0, design=design)
            rpc("workflow/manage/publish", id=design["id"], revision=saved["revision"])
            run = rpc(
                "run/submit", workflow=design["id"], input={"prompt": "Hello"}, idempotencyKey="preview"
            )["runId"]
            stream_request = urllib.request.Request(
                f"http://127.0.0.1:{port}/v1/runs/{run}/stream",
                headers={"Authorization": "Bearer " + operator},
            )
            with urllib.request.urlopen(stream_request, timeout=12) as response:
                events = response.read().decode()
            final = rpc("run/get", runId=run)
            assert (
                final["state"] == "completed"
                and final["result"] == "Hello world"
                and '"text":"Hello"' in events
            ), (final, events[-2000:])
            usage = rpc("usage/get", runId=run)
            assert usage["calls"] == 1 and usage["reportedOutput"] == 2 and usage["unsettled"] == 0, usage
            assert all(e["type"] != "assistant.preview" for e in rpc("execution/trace", runId=run))
            history_row = dict(
                id="history",
                title="History",
                kind="Agent",
                provider="local",
                model="fixture",
                history=True,
                contextBytes=3200,
                text="{{input}}",
                routes=[dict(id="done", label="Done", to="$finish")],
            )
            entry = dict(
                id="entry",
                title="Input",
                kind="Text input",
                text="Input",
                routes=[dict(id="done", label="Done", to="history")],
            )
            graph = dict(id="history-check", title="Context check", start="entry", rows=[entry, history_row])
            draft = rpc("workflow/manage/save", id=graph["id"], revision=0, design=graph)
            rpc("workflow/manage/publish", id=graph["id"], revision=draft["revision"])
            session = rpc("session/start", workflow=graph["id"])["sessionId"]
            compacted = False
            for i in range(5):
                result = execute(session, {"message": f"turn-{i} " + "x" * 650})
                assert result["state"] == "completed", result
                for event in rpc("execution/trace", runId=result["runId"]):
                    if event["type"] == "context.compacted":
                        compacted = True
                        assert event["payload"]["beforeBytes"] > 3200 >= event["payload"]["afterBytes"]
            final_messages = json.dumps(simulator.messages[-1])
            assert (
                compacted
                and "turn-0" in final_messages
                and "turn-4" in final_messages
                and "turn-1" not in final_messages
            )

        for example in ("independent-review", "reviewed-workspace"):
            graph = json.loads((ROOT / f"examples/tool-platform/workflows/{example}.json").read_text())
            if example == "reviewed-workspace":
                graph["rows"][3]["tools"] = ["workflow:independent-review@" + child_version]
            saved = rpc("workflow/manage/save", id=example, revision=0, design=graph)
            assert not (
                issues := rpc("workflow/manage/check", id=example, revision=saved["revision"])["errors"]
            ), issues
            published = rpc("workflow/manage/publish", id=example, revision=saved["revision"])
            if example == "independent-review":
                child_version = published["basis"]

        if live_model:
            graph = json.loads(
                (ROOT / "examples/tool-platform/workflows/workspace-assistant.json").read_text()
            )
            graph["rows"][1]["model"] = live_model
            name = graph["id"]
            saved = rpc("workflow/manage/save", id=name, revision=0, design=graph)
            rpc("workflow/manage/publish", id=name, revision=saved["revision"])
            session = rpc("session/start", workflow=name, workspaceId="lab")["sessionId"]
            task = "Fix the incorrect average in src/report.py. Inspect the file, patch it, and run verify_workspace to confirm the fix."
            started = time.monotonic()
            run = rpc("run/submit", sessionId=session, input={"prompt": task}, idempotencyKey=session)[
                "runId"
            ]
            for _ in range(3600):
                result = rpc("run/get", runId=run)
                if result["state"] not in ("running", "queued", "resuming"):
                    break
                time.sleep(0.1)
            trace = []
            while True:
                page = rpc("execution/trace", runId=run, afterSequence=trace[-1]["sequence"] if trace else 0)
                trace.extend(page)
                if len(page) < 64:
                    break
            verification = test_tool("verify_workspace", {})
            command = json.loads(verification["result"])
            assert (
                command["exitCode"] == 0
                and (workspace / "notes.txt").read_bytes()
                == (ROOT / "examples/tool-platform/fixture/notes.txt").read_bytes()
            ), command
            assert result["state"] == "completed" and any(
                e["type"] == "tool.completed" and e["payload"].get("tool") == "verify_workspace"
                for e in trace
            ), (
                result["state"],
                [(e["type"], e["payload"].get("tool")) for e in trace if e["type"].startswith("tool.")],
            )
            print(
                json.dumps(
                    {
                        "verification": command,
                        "task": "workspace repair",
                        "model": live_model,
                        "state": result["state"],
                        "reason": result.get("reason"),
                        "durationSeconds": round(time.monotonic() - started, 2),
                        "usage": rpc("usage/get", runId=run),
                        "calls": [e["payload"].get("tool") for e in trace if e["type"] == "tool.started"],
                        "fixed": (workspace / "src/report.py").read_text()
                        != (ROOT / "examples/tool-platform/fixture/src/report.py").read_text(),
                    },
                    indent=2,
                ),
                flush=True,
            )
            # Exercise a separate conversational workflow with read-only capabilities.
            inspection = json.loads(
                (ROOT / "examples/tool-platform/workflows/workspace-assistant.json").read_text()
            )
            inspection["id"] = "inspect-workspace"
            inspect_row = inspection["rows"][1]
            inspect_row.update(model=live_model, tools=["workspace_read"], skills=[], history=True)
            saved = rpc("workflow/manage/save", id=inspection["id"], revision=0, design=inspection)
            rpc("workflow/manage/publish", id=inspection["id"], revision=saved["revision"])
            inspection_session = rpc("session/start", workflow=inspection["id"], workspaceId="lab")[
                "sessionId"
            ]

            def conversation(prompt):
                rid = rpc(
                    "run/submit",
                    sessionId=inspection_session,
                    input={"prompt": prompt},
                    idempotencyKey=secrets.token_hex(12),
                )["runId"]
                for _ in range(1200):
                    reply = rpc("run/get", runId=rid)
                    if reply["state"] not in ("queued", "resuming", "running"):
                        assert reply["state"] == "completed", reply
                        return reply
                    time.sleep(0.1)
                raise AssertionError("Live conversation timed out")

            unchanged = (workspace / "src/report.py").read_bytes()
            answer = conversation(
                "Use workspace_read with path src/report.py, start 1, count 8. Explain the function briefly. Remember my project label: violet-lantern."
            )
            assert any(
                e["type"] == "tool.completed" and e["payload"].get("tool") == "workspace_read"
                for e in rpc("execution/trace", runId=answer["runId"])
            )
            assert (workspace / "src/report.py").read_bytes() == unchanged
            print(
                json.dumps(
                    {
                        "task": "inspection",
                        "result": answer["result"],
                        "usage": rpc("usage/get", runId=answer["runId"]),
                    }
                ),
                flush=True,
            )
            shutil.copyfile(
                ROOT / "examples/tool-platform/fixture/src/report.py", workspace / "src/report.py"
            )
        # Exercise the shipped file-processing design through normal publication and binding.
        processing = json.loads((ROOT / "examples/tool-platform/workflows/file-processing.json").read_text())
        saved = rpc("workflow/manage/save", id=processing["id"], revision=0, design=processing)
        rpc("workflow/manage/publish", id=processing["id"], revision=saved["revision"])
        fs_session = rpc("session/start", workflow=processing["id"], workspaceId="lab")["sessionId"]
        file_run = rpc(
            "run/submit", sessionId=fs_session, input={"prompt": "notes.txt"}, idempotencyKey=fs_session
        )["runId"]
        for _ in range(200):
            observation = rpc("run/get", runId=file_run)
            if observation["state"] not in ("queued", "running", "resuming"):
                break
            time.sleep(0.05)
        expected_words = len((workspace / "notes.txt").read_text().split())
        assert (
            observation["state"] == "completed"
            and int(json.loads(observation["result"])["stdout"]) == expected_words
        ), observation
        retained = rpc("execution/artifacts", runId=file_run)
        assert (
            len(retained) == 1
            and int(rpc("execution/artifact", runId=file_run, artifactId=retained[0]["id"])["text"])
            == expected_words
        )
        if os.getenv("XIN_TOOL_METRICS") == "1":
            import statistics

            # Sample only descendants of the isolated service. Summed RSS can double-count shared pages.
            stop = threading.Event()
            peaks = []

            def sample_sandbox():
                while not stop.is_set():
                    stack, seen, resident = [proc.pid], set(), 0
                    while stack:
                        pid = stack.pop()
                        if pid in seen:
                            continue
                        seen.add(pid)
                        try:
                            if pid != proc.pid:
                                resident += int(
                                    Path(f"/proc/{pid}/statm").read_text().split()[1]
                                ) * os.sysconf("SC_PAGE_SIZE")
                            for file in Path(f"/proc/{pid}/task").glob("*/children"):
                                stack.extend(int(child) for child in file.read_text().split())
                        except (OSError, ValueError, IndexError):
                            pass
                    peaks.append(resident)
                    stop.wait(0.005)

            sampler = threading.Thread(target=sample_sandbox)
            sampler.start()
            try:
                for _ in range(3):
                    test_tool("verify_workspace", {})
            finally:
                stop.set()
                sampler.join()
            print(
                f"Maximum sampled sandbox descendant RSS for Python verification: {max(peaks) / 1048576:.1f} MiB"
            )
            duration = []
            total = []
            for _ in range(10):
                sample_session = rpc("workflow/manage/tool-test-session", tool="count_words")["sessionId"]
                start = time.monotonic()
                sample = execute(sample_session, {"text": "one two three"})
                total.append((time.monotonic() - start) * 1000)
                command = json.loads(sample["result"])
                assert command["stdout"].strip() == "3"
                duration.append(command["durationMs"])
            print(
                f"Word count, 10 repetitions: median sandbox process {statistics.median(duration):.1f} ms; "
                f"median admission through observed completion {statistics.median(total):.1f} ms."
            )
        parameters = {
            "executable": "count",
            "arguments": ["-l", "report.py"],
            "workingDirectory": "src",
            "stdin": "",
            "timeoutSeconds": 3,
        }
        counted = test_tool("run_process", parameters)
        assert (
            counted["state"] == "completed" and json.loads(counted["result"])["stdout"].split()[0] == "2"
        ), counted
        assert test_tool("run_process", dict(parameters, executable="sh"))["state"] == "failed"
        assert test_tool("run_process", dict(parameters, workingDirectory="../"))["state"] == "failed"
        ordinary = test_tool("package_echo", {"text": "safe input"})
        assert json.loads(ordinary["result"])["stdout"] == "safe input", ordinary
        for tool_name in ("slow_tool", "invalid_output"):
            failure = test_tool(tool_name, {"text": "input"})
            assert failure["state"] == "failed" and any(
                e["type"] == "tool.failed" for e in rpc("execution/trace", runId=failure["runId"])
            ), failure
        # This principal can select the workspace and the patch tool but lacks its write capability.
        read_only = open_service(url, runner)
        try:
            design = dict(
                id="readonly-check",
                title="Read-only workspace check",
                start="ask",
                rows=[
                    dict(
                        id="ask",
                        title="Request",
                        kind="Text input",
                        text="Patch",
                        routes=[dict(id="done", label="Done", to="patch")],
                    ),
                    dict(
                        id="patch",
                        title="Patch",
                        kind=kind,
                        text="{{input}}",
                        configuration={"tool": "workspace_patch"},
                        routes=[dict(id="Done", label="Done", to="$finish")],
                    ),
                ],
            )
            saved = rpc("workflow/manage/save", id=design["id"], revision=0, design=design)
            rpc("workflow/manage/publish", id=design["id"], revision=saved["revision"])
            readonly_session = request(
                read_only, "session/start", {"workflow": design["id"], "workspaceId": "lab"}
            )["sessionId"]
            original_note = (workspace / "notes.txt").read_bytes()
            denied = execute(
                readonly_session,
                {"path": "notes.txt", "expected": "Analyst", "replacement": "Changed"},
                read_only,
            )
            assert denied["state"] == "failed" and (workspace / "notes.txt").read_bytes() == original_note
        finally:
            read_only.close()
        cancel_session = rpc("workflow/manage/tool-test-session", tool="slow_tool")["sessionId"]
        cancel_id = rpc(
            "run/submit",
            sessionId=cancel_session,
            input={"prompt": '{"text":""}'},
            idempotencyKey=cancel_session,
        )["runId"]
        for _ in range(100):
            if any(e["type"] == "tool.started" for e in rpc("execution/trace", runId=cancel_id)):
                break
            time.sleep(0.01)
        rpc("run/cancel", runId=cancel_id)
        for _ in range(100):
            cancelled = rpc("run/get", runId=cancel_id)
            if cancelled["state"] == "cancelled":
                break
            time.sleep(0.03)
        assert cancelled["state"] == "cancelled", cancelled
        rejected = test_tool("calculate_statistics", {"values": ["wrong type"]})
        assert rejected["state"] == "failed", rejected
        result = test_tool("verify_workspace", {})
        assert result["state"] == "completed" and json.loads(result["result"])["exitCode"] != 0, result
        result = test_tool(
            "workspace_patch",
            {
                "path": "src/report.py",
                "expected": "return sum(values)",
                "replacement": "return sum(values) / len(values)",
            },
        )
        assert result["state"] == "completed", result
        assert json.loads(test_tool("verify_workspace", {})["result"])["exitCode"] == 0
        assert (workspace / "notes.txt").read_text() == (
            ROOT / "examples/tool-platform/fixture/notes.txt"
        ).read_text()
        assert (
            test_tool(
                "workspace_patch", {"path": "src/report.py", "expected": "unknown target", "replacement": ""}
            )["state"]
            == "failed"
        )
        protected = directory / "outside"
        protected.write_text("private")
        (workspace / "linked").symlink_to(protected)
        os.link(protected, workspace / "hardlink")
        for path in ("../outside", "linked", "hardlink", str(protected)):
            assert test_tool("workspace_read", {"path": path, "start": 1, "count": 1})["state"] == "failed", (
                path
            )
        assert test_tool("verify_workspace", {})["state"] == "failed"
        result = test_tool("log_output", {"text": "X" * 1500})
        output = json.loads(result["result"])
        assert output["truncated"] and len(output["stdout"]) <= 512
        data = rpc("execution/artifact", runId=result["runId"], artifactId=output["artifact"], offset=0)
        assert "X" * 1500 in data["text"]

        def publish(design):
            saved = rpc("workflow/manage/save", id=design["id"], revision=0, design=design)
            return rpc("workflow/manage/publish", id=design["id"], revision=saved["revision"])["basis"]

        entry = dict(
            id="ask",
            title="Input",
            kind="Text input",
            text="Text",
            routes=[dict(id="done", label="Done", to="work")],
        )
        wrapped = dict(
            id="work",
            title="Invoke",
            kind=kind,
            text='{"text":"{{input}}"}',
            configuration={"tool": "approved_count"},
            routes=[dict(id="Done", label="Done", to="$finish", value="{{work.stdout}}")],
        )
        child_version = publish(
            dict(
                id="approval-wrapper",
                title="Approved word count",
                start="ask",
                rows=[entry, wrapped],
                callable=dict(
                    description="Count words with approval",
                    input=dict(type="string"),
                    output=dict(type="string"),
                    grants=["tool/approved_count"],
                ),
            )
        )
        parent = dict(
            id="work",
            title="Request a count",
            kind="Agent",
            text="{{input}}",
            model="default",
            tools=["workflow:approval-wrapper@" + child_version],
            routes=[dict(id="done", label="Done", to="$finish")],
        )
        if live_model:
            parent.update(
                provider="local",
                model=live_model,
                maxOutputTokens=512,
                text="Call the approved word-count workflow with exactly this input, then report its numeric result: {{input}}",
            )
        publish(
            dict(id="agent-approval", title="Ask for an approved count", start="ask", rows=[entry, parent])
        )
        rid = rpc(
            "run/submit",
            workflow="agent-approval",
            input={"prompt": "one two"},
            idempotencyKey="agent-approval",
        )["runId"]
        for _ in range(2400 if live_model else 200):
            decisions = rpc("interaction/list", runId=rid)
            if decisions:
                break
            time.sleep(0.05)
        assert decisions and decisions[0]["runId"] != rid and decisions[0]["authority"] == "operator", (
            decisions
        )
        decision = decisions[0]
        rpc(
            "interaction/respond",
            interactionId=decision["interactionId"],
            expectedRevision=decision["revision"],
            response="approve",
            idempotencyKey="one-approval",
        )
        for _ in range(2400 if live_model else 200):
            approved = rpc("run/get", runId=rid)
            if approved["state"] in ("completed", "failed", "uncertain"):
                break
            time.sleep(0.05)
        assert (
            approved["state"] == "completed"
            and rpc("execution/children", runId=rid)[0]["output"].strip() == "2"
        ), approved
        if live_model:
            print(
                json.dumps(
                    {
                        "task": "approve once",
                        "result": approved["result"],
                        "usage": rpc("usage/get", runId=rid),
                    }
                ),
                flush=True,
            )
        else:
            assert approved["result"].strip() == "2", approved

        for answer in ("reject", "approve"):
            pending = test_tool("approved_count", {"text": "one two"})
            assert pending["state"] == "suspended", pending
            if answer == "approve":
                restart()
            decision = rpc("interaction/list", runId=pending["runId"])[0]
            assert decision["authority"] == "operator" and "one two" in decision["description"], decision
            rpc(
                "interaction/respond",
                interactionId=decision["interactionId"],
                expectedRevision=decision["revision"],
                response=answer,
                idempotencyKey=secrets.token_hex(12),
            )
            for _ in range(100):
                result = rpc("run/get", runId=pending["runId"])
                if result["state"] in ("completed", "failed", "uncertain"):
                    break
                time.sleep(0.05)
            assert result["state"] == ("completed" if answer == "approve" else "failed"), result
        # Stop between approval consumption and process completion. The side effect must never be dispatched twice.
        for typed_failure_edge in (False, True):
            if typed_failure_edge:
                graph = dict(
                    id="uncertain-with-handler",
                    title="Uncertain tool",
                    start="work",
                    data=dict(version=2, variables=[], result={"type": "string"}),
                    rows=[
                        dict(
                            id="work",
                            title="Work",
                            kind=kind,
                            text="",
                            configuration={"tool": "approved_wait"},
                            value={"kind": "literal", "value": {"text": ""}},
                            routes=[
                                dict(
                                    id="Done",
                                    label="Done",
                                    to="$finish",
                                    **{"return": {"kind": "literal", "value": "done"}},
                                ),
                                dict(
                                    id="failed",
                                    label="Failed",
                                    to="$finish",
                                    **{
                                        "return": {
                                            "kind": "reference",
                                            "source": "failure.work.code",
                                        }
                                    },
                                ),
                            ],
                        )
                    ],
                )
                publish_typed(graph)
                rid = rpc(
                    "run/submit", workflow=graph["id"], idempotencyKey="uncertain-edge"
                )["runId"]
                for _ in range(200):
                    if rpc("run/get", runId=rid)["state"] == "suspended":
                        break
                    time.sleep(0.05)
            else:
                interrupted = test_tool("approved_wait", {"text": ""})
                rid = interrupted["runId"]
            request_item = rpc("interaction/list", runId=rid)[0]
            response = dict(
                interactionId=request_item["interactionId"],
                expectedRevision=request_item["revision"],
                response="approve",
                idempotencyKey="approve-once-" + str(typed_failure_edge),
            )
            rpc("interaction/respond", **response)
            for _ in range(150):
                if any(
                    e["type"] == "tool.approved"
                    for e in rpc("execution/trace", runId=rid)
                ):
                    break
                time.sleep(0.02)
            else:
                raise AssertionError("Approval consumption was not observed")
            restart()
            for _ in range(100):
                recovered = rpc("run/get", runId=rid)
                if recovered["state"] in (
                    "uncertain",
                    "completed",
                    "interrupted",
                    "failed",
                ):
                    break
                time.sleep(0.05)
            assert recovered["state"] == "uncertain", (
                recovered,
                rpc("execution/trace", runId=rid)[-5:],
            )
            rpc("interaction/respond", **response)
            events = rpc("execution/trace", runId=rid)
            assert (
                sum(e["type"] == "tool.approved" for e in events) == 1
                and sum(e["type"] == "tool.started" for e in events) == 1
            )
        waiting = test_tool("approved_count", {"text": "cannot run after expiry"})
        decision = rpc("interaction/list", runId=waiting["runId"])[0]
        with sqlite3.connect(directory / "state/xin.db") as ledger:
            ledger.execute(
                "UPDATE block_questions SET expires='2000-01-01T00:00:00Z' WHERE id=?",
                (decision["interactionId"],),
            )
        try:
            rpc(
                "interaction/respond",
                interactionId=decision["interactionId"],
                expectedRevision=1,
                response="approve",
                idempotencyKey="expired",
            )
        except ValueError as error:
            assert "interaction_closed_or_stale" in str(error), error
        else:
            raise AssertionError("Expired approval was accepted")
        assert not any(e["type"] == "tool.started" for e in rpc("execution/trace", runId=waiting["runId"]))
        if live_model:
            assert rpc("session/get", sessionId=inspection_session)["workspaceId"] == "lab"
            answer = conversation("What was my project label? Give just the label.")
            assert "violet-lantern" in answer["result"].lower(), answer
            print(
                json.dumps(
                    {
                        "task": "session continuation after restart",
                        "result": answer["result"],
                        "usage": rpc("usage/get", runId=answer["runId"]),
                    }
                ),
                flush=True,
            )
        # Activating a new resource at restart changes the policy of the recovery fixture.
        command_manifest = (ROOT / "examples/tools/word-count/tool.toml").read_text().replace(
            'name = "count_words"', 'name = "ui_word_count"'
        )
        command_params = dict(manifest=base64.b64encode(command_manifest.encode()).decode())
        pending = rpc("tool/register", **command_params)
        assert pending["id"] == "ui_word_count" and pending["restartRequired"] is True
        assert rpc("tool/register", **command_params) == pending
        ws.close()
    finally:
        if "ws" in locals():
            ws.close()
        proc.terminate()
        proc.wait(timeout=15)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as root:
        if model := os.getenv("XIN_QUALIFY_OLLAMA_MODEL"):
            exercise(Path(root), model)
        else:
            with ThreadingHTTPServer(("127.0.0.1", 0), ContextFixture) as simulator:
                simulator.messages = []
                threading.Thread(target=simulator.serve_forever, daemon=True).start()
                try:
                    exercise(Path(root), simulator=simulator)
                finally:
                    simulator.shutdown()
    print("Registered tool journeys passed.")
