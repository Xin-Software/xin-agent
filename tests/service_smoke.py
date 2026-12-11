"""Exercise a release binary with real SQLite, HTTP and WebSocket connections."""
import concurrent.futures
import hashlib
import hmac
from http import server as http_server
import threading
import uuid
import json
import os
import secrets
import shutil
import socket
import sqlite3
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request

import websocket
from workflow_invocation import typed_graph, ret, ref
from workflow_authoring import row, route


def exercise(binary, directory):
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        port = listener.getsockname()[1]
    base = f"http://127.0.0.1:{port}"
    runner, operator = secrets.token_hex(32), secrets.token_hex(32)
    env = dict(os.environ, XIN_EXAMPLE_WORKFLOWS="1", XIN_PORT=str(port), XIN_STATE=directory,
               XIN_RUNNER_TOKEN=runner, XIN_OPERATOR_TOKEN=operator,
               XIN_WORKFLOWS=os.path.abspath("examples/workflows"), XIN_SKILLS=os.path.abspath("examples/skills"),
               XIN_PROVIDER="fixture")
    workflows = os.path.join(directory, "workflows")
    os.mkdir(workflows)
    env["XIN_WORKFLOWS"]=workflows
    designs=[json.load(open("examples/workflows/"+name)) for name in ("approve-request.json","read-review.json")]
    loop_body=json.load(open("examples/typed-workflows/counter-iteration.json"))
    loop_body["id"]="trace-iteration"
    next(r for r in loop_body["rows"] if r["id"]=="check")["right"]["value"]=20
    designs.append(loop_body)
    ai_host = "Xin.Agent.AI" in binary
    with open(binary + ".deps.json") as deps:
        packages = json.load(deps)["libraries"]
    assert any(pkg.startswith("Elsa.Persistence.Dapper/") for pkg in packages)
    assert not any("EntityFrameworkCore" in pkg or "Persistence.EFCore" in pkg for pkg in packages)
    if not ai_host:
        assert not any(pkg.startswith(("Microsoft.Agents.AI/", "Microsoft.Extensions.AI", "OpenAI/")) for pkg in packages)
    if ai_host:
        env["XIN_PROFILES"] = os.path.abspath("examples/profiles.json")
        steps=[dict(row("step-"+str(i),"Inference","",[route("response","Response","step-"+str(i+1) if i<4 else "ret"),route("operational","Propagate","op-"+str(i))]),
            value=ref("ports.entry.done")) for i in range(5)]
        designs.append(typed_graph("budget-limit",[*steps,ret("ret","ports.step-4.response"),*[ret("op-"+str(i)) for i in range(5)]]))
        approval=dict(row("approval","Confirmation","",[route("approve","Approve","agent"),route("reject","Reject","no"),route("operational","Propagate","op")]),value={"kind":"literal","value":"service_name:{}"})
        agent=dict(row("agent","Agent","",[route("done","Done","ret")]),tools=["service_name"],value=ref("ports.entry.done"))
        designs.append(typed_graph("smoke-live",[approval,agent,ret("ret","ports.agent.done"),ret("no","ports.entry.done"),ret("op")]))
    event_secret = secrets.token_hex(32)
    env["XIN_EVENT_TOKEN"] = secrets.token_hex(32)
    env["XIN_EVENT_SECRET"] = event_secret
    env["XIN_PREVIOUS_EVENT_SECRET"] = secrets.token_hex(32)
    env["XIN_EXECUTION_SLOTS"] = "2"
    env["Limits__Activities"] = "512"
    remote_keys = []
    human_approved = threading.Event()
    input_received = threading.Event()
    cancellations = []
    responses = []

    class Remote(http_server.BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def reply(self, value):
            body = json.dumps(value).encode()
            self.send_response(200)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def do_POST(self):
            if self.path == "/tasks/test-1/respond":
                value = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
                assert human_approved.is_set() and self.headers["If-Match"] == '"request-2"'
                assert value == {"checkpoint":"request-2","response":"continue"}
                responses.append(self.headers["Idempotency-Key"])
                input_received.set()
                self.reply({"received": True})
                return
            if self.path == "/tasks/cancel-1/cancel":
                cancellations.append(self.headers["Idempotency-Key"])
                self.reply({"received":True})
                return
            assert self.path == "/tasks"
            body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            if body["input"] == "cancel me":
                self.reply({"id":"cancel-1"})
                return
            remote_keys.append(self.headers["Idempotency-Key"])
            if len(remote_keys) > 1: self.reply({"id": "test-1"})

        def do_GET(self):
            if self.path == "/tasks/test-1":
                if not human_approved.is_set(): self.reply({"status":"approval","checkpoint":"request-1"})
                elif not input_received.is_set(): self.reply({"status":"input","checkpoint":"request-2"})
                else: self.reply({"status":"done"})
            elif self.path == "/tasks/cancel-1": self.reply({"status":"stopped" if cancellations else "working"})
            elif self.path == "/tasks/test-1/result":
                self.reply({"value": "verified remote result"})
            else:
                self.send_error(404)

    remote = http_server.ThreadingHTTPServer(("127.0.0.1", 0), Remote)
    threading.Thread(target=remote.serve_forever, daemon=True).start()
    contract = os.path.join(directory, "endpoint.json")
    with open(contract, "w") as f:
        json.dump(dict(origin=f"http://127.0.0.1:{remote.server_port}", create="/tasks", status="/tasks/{id}",
                       result="/tasks/{id}/result", idField="id", stateField="status", resultField="value",
                       completeState="done", failedState="failed", idempotentCreate=True, humanOnlyState="approval", checkpointField="checkpoint", inputState="input", respond="/tasks/{id}/respond", cancel="/tasks/{id}/cancel", cancelledState="stopped"), f)
    env["XIN_EXTERNAL_CONTRACT"] = contract
    if os.getenv("XIN_TEST_SANDBOX") == "1":
        with open("examples/commands.json") as fixture:
            commands = json.load(fixture)
        commands.append(dict(name="approved", executable="/usr/bin/curl",
                             arguments=["--silent", "--fail", "--unix-socket", "/run/xin-egress/test", "http://task.invalid/tasks/test-1/result"],
                             network="whitelist", targets=[dict(name="test", address="127.0.0.1", port=remote.server_port)]))
        commands.extend([dict(name="oversize", executable="/usr/bin/head", arguments=["-c", "9000", "/dev/zero"], network="none"),
                         dict(name="slow", executable="/usr/bin/sh", arguments=["-c", "sleep 30 & wait"], network="none")])
        commands.append(dict(name="blocked", executable="/usr/bin/curl",
                             arguments=["--silent", "--fail", "--max-time", "1", f"http://127.0.0.1:{remote.server_port}/tasks/test-1/result"],
                             network="none"))
        if ai_host:
            work=dict(row("agent","Agent","",[route("done","Done","ret")]),tools=["command:count"],value={"kind":"literal","value":json.dumps({"stdin":"fixture"})})
            designs.append(typed_graph("command-agent",[work,ret("ret","ports.agent.done")]))
        env["XIN_NETWORK"] = "whitelist"
        env["XIN_NETWORK_TARGETS"] = f"127.0.0.1:{remote.server_port}"
        env["XIN_COMMANDS"] = os.path.join(directory, "commands.json")
        with open(env["XIN_COMMANDS"], "w") as fixture:
            json.dump(commands, fixture)
    env.pop("XIN_DEFAULT_WORKFLOW", None)

    def http(path, body=None, token=runner, status=200):
        req = urllib.request.Request(base + path, data=None if body is None else json.dumps(body).encode(),
                                     headers={"Content-Type": "application/json", "Authorization": "Bearer " + token})
        try:
            reply = urllib.request.urlopen(req, timeout=4)
        except urllib.error.HTTPError as ex:
            reply = ex
        with reply:
            assert reply.status == status, (path, reply.status, reply.read())
            return json.loads(reply.read() or b'null')

    def start():
        began = time.monotonic()
        proc = subprocess.Popen([binary], env=env, cwd=directory)
        for _ in range(200):
            if proc.poll() is not None:
                raise RuntimeError("service exited during startup")
            try:
                http("/health/ready")
                print(f"ready_seconds={time.monotonic()-began:.3f}")
                return proc
            except (AssertionError, OSError):
                time.sleep(.1)
        proc.kill()
        proc.wait()
        raise TimeoutError("startup")

    def wait(run, state):
        for _ in range(120):
            result = http("/v1/runs/" + run)
            if result["state"] == state:
                return result
            time.sleep(.1)
        raise AssertionError((result, [e for e in http("/v1/runs/"+run+"/trace") if "failed" in e["type"] or "invocation" in e["type"]]))

    def rpc(ws, method, **params):
        ws.send(json.dumps(dict(jsonrpc="2.0", id=method, method=method, params=params)))
        reply = json.loads(ws.recv())
        assert reply["id"] == method and "result" in reply, reply
        return reply["result"]

    def connect():
        ws = websocket.create_connection(base.replace("http:", "ws:") + "/v1/ws", timeout=6,
                                         suppress_origin=True, header=["Authorization: Bearer " + runner])
        assert rpc(ws, "initialize")["protocolVersion"] == 1
        return ws

    submit = dict(workflow="confirm", input={"value": "persisted"}, idempotencyKey="gate")
    proc = start()
    def publish_graph(graph, revision=0, basis=None):
        socket_client=websocket.create_connection(base.replace("http:","ws:")+"/v1/ws",suppress_origin=True,header=["Authorization: Bearer "+operator])
        try:
            rpc(socket_client,"initialize")
            saved=rpc(socket_client,"workflow/manage/save",id=graph["id"],revision=revision,published=basis,dataVersion=2,design=graph)
            errors=rpc(socket_client,"workflow/manage/check",id=graph["id"],revision=saved["revision"],published=basis)["errors"]
            assert not errors,errors
            return rpc(socket_client,"workflow/manage/publish",id=graph["id"],revision=saved["revision"],published=basis)
        finally:socket_client.close()
    published={graph["id"]:publish_graph(graph) for graph in designs}
    trace_graph=json.load(open("examples/typed-workflows/counter.json"))
    trace_graph["id"]="long-trace"
    trace_graph["callable"]["input"]["contract"]={"type":"string"}
    trace_graph["callable"]["grants"]=["workflow/trace-iteration"]
    trace_loop=next(r for r in trace_graph["rows"] if r["kind"]=="Loop")
    trace_loop["tools"]=["workflow:trace-iteration@"+published["trace-iteration"]["basis"]]
    trace_loop["value"]={"kind":"literal","value":0}
    publish_graph(trace_graph)
    def measure(stage):
        with open(f"/proc/{proc.pid}/status") as f:
            rss = next(int(l.split()[1]) for l in f if l.startswith("VmRSS:"))
        size = sum(os.path.getsize(os.path.join(env["XIN_STATE"], f)) for f in os.listdir(env["XIN_STATE"])
                   if f in ("elsa.db", "xin.db") or f.endswith(("-wal", "-shm")))
        print(f"stage={stage} rss_kib={rss} sqlite_bytes={size}")

    try:
        measure("ready")
        def ticks():
            with open(f"/proc/{proc.pid}/stat") as stat:
                fields = stat.read().rsplit(")", 1)[1].split()
                return int(fields[11]) + int(fields[12])
        time.sleep(2)
        start_ticks = ticks()
        began = time.monotonic()
        time.sleep(1)
        print(f"idle_cpu_percent={(ticks()-start_ticks)*100/os.sysconf('SC_CLK_TCK')/(time.monotonic()-began):.2f}")
        http("/v1/runs", token="wrong", status=401)
        http("/v1/runs", dict(submit, input={"value": runner}), status=422)
        http("/v1/runs", {"input": {"value": "x"}}, status=422)
        with concurrent.futures.ThreadPoolExecutor(8) as pool:
            ids = {r["runId"] for r in pool.map(lambda _: http("/v1/runs", submit, status=202), range(12))}
        assert len(ids) == 1
        gate = ids.pop()
        wait(gate, "suspended")
        measure("suspended")
        http("/v1/runs", dict(submit, input={"value": "changed"}), status=409)
        author_gate = http("/v1/runs", dict(submit, workflow="approve-request", idempotencyKey="authored"), status=202)["runId"]
        wait(author_gate, "suspended")
        skill = http("/v1/resources")[0]
        lookup = http("/v1/runs", dict(submit, workflow="read-instructions", input={"value": "review"}, idempotencyKey="skill"), status=202)["runId"]
        assert "boundary input" in wait(lookup, "completed")["result"]
        assert http("/v1/runs/" + lookup + "/resources")[0]["revision"] == skill["revision"]
        assert http("/v1/runs/" + lookup + "/trace?resourceId=" + skill["id"])[0]["type"] == "resource.resolved"
        assert http("/v1/runs/" + lookup + "/trace?workflow=unrelated") == []
        assert http("/v1/runs/" + lookup + "/trace?workflow=read-instructions&outcome=completed")
        http("/v1/runs/" + lookup + "/trace?from=no-date", status=422)
        ws = connect()
        for raw, code in [("{", -32700), ("[]", -32600),
                          (json.dumps({"jsonrpc": "2.0", "id": "bad", "method": "missing"}), -32601),
                          (json.dumps({"jsonrpc": "2.0", "id": 42, "method": "run/get", "params": []}), -32602)]:
            ws.send(raw)
            assert json.loads(ws.recv())["error"]["code"] == code
        slow = connect()
        slow.sock.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 4096)
        rpc(slow, "execution/subscribe", runId=gate)
        assert rpc(ws, "run/submit", input={"value": "hi"})["selectionRequired"]
        assert rpc(ws, "session/start")["selectionRequired"]
        rpc(ws, "workflow/default", workflow="echo")
        session = rpc(ws, "session/start")
        turn = rpc(ws, "run/submit", sessionId=session["sessionId"], input={"value": "hello"}, idempotencyKey="session")
        assert wait(turn["runId"], "completed")["result"] == "hello"
        assert rpc(ws, "session/get", sessionId=session["sessionId"])["revision"] == 1
        other = rpc(ws, "run/submit", workflow="echo", input={"value": "independent"}, idempotencyKey="echo")
        assert wait(other["runId"], "completed")["result"] == "independent"
        rpc(ws, "execution/subscribe", runId=gate)
        first = json.loads(ws.recv())["params"]
        assert first["sequence"] == 1
        pending_journal = http("/v1/runs/" + gate + "/events")
        for expected in pending_journal:
            time.sleep(.035)
            assert json.loads(slow.recv())["params"] == expected
        slow.close()
        ws.close()
        owned = http("/v1/runs", dict(submit, workflow="echo"), token=operator, status=202)["runId"]
        http("/v1/operator/runs/" + owned, status=403)
        assert http("/v1/operator/runs/" + owned, token=operator)["runId"] == owned
        http("/v1/runs/" + owned, status=404)
        http("/v1/runs/" + owned + "/cancel", {}, status=404)
        if "local" in [w["name"] for w in http("/v1/workflows")]:
            files = http("/v1/sessions", {"workflow": "local"})
            for n, action in enumerate([dict(operation="write", name="hello", text="world"),
                                         dict(operation="read", name="hello"),
                                         dict(operation="command", command="count", stdin="hello")]):
                turn = http("/v1/runs", dict(sessionId=files["sessionId"], input={"value": json.dumps(action)}, idempotencyKey="files-"+str(n)), status=202)
                assert wait(turn["runId"], "completed")["result"].strip() == ["written", "world", "5"][n]
            for command, expected in [("approved", "completed"), ("blocked", "failed"), ("unknown", "failed"), ("oversize", "failed")]:
                turn = http("/v1/runs", dict(workflow="local", input={"value": json.dumps(dict(operation="command", command=command))}, idempotencyKey="command-"+command), status=202)
                result = wait(turn["runId"], expected)
                if command == "approved": assert json.loads(result["result"])["value"] == "verified remote result"
            slow = http("/v1/runs", dict(workflow="local", input={"value": json.dumps(dict(operation="command", command="slow"))}, idempotencyKey="slow"), status=202)["runId"]
            for _ in range(100):
                if any(e["type"] == "tool.started" for e in http("/v1/runs/"+slow+"/events")): break
                time.sleep(.05)
            before = time.monotonic()
            http("/v1/runs/"+slow+"/cancel", {})
            for _ in range(40):
                cancelled = http("/v1/runs/"+slow)
                if cancelled["state"] in ("cancelled", "interrupted", "failed"): break
                time.sleep(.05)
            assert cancelled["state"] in ("cancelled", "interrupted", "failed") and time.monotonic()-before < 3, cancelled
        if "agent" in [w["name"] for w in http("/v1/workflows")]:
            for workflow, calls in [("inference", 1), ("agent", 1), ("tool-loop", 2), ("chain", 2), ("parallel-review", 2), ("budget-review", 1), ("composed", 2), ("classified", 1), ("synthesized-review", 3)]:
                ai = http("/v1/runs", dict(submit, workflow=workflow, idempotencyKey=workflow), status=202)["runId"]
                wait(ai, "completed")
                usage = http("/v1/runs/" + ai + "/usage")
                assert usage["calls"] == calls and usage["unsettled"] == 0, (workflow,usage)
            ms = http("/v1/sessions", {"workflow": "agent"})
            for turn_no in (1, 2):
                turn = http("/v1/runs", dict(sessionId=ms["sessionId"], input={"value":"use the tool"},
                            idempotencyKey=f"agent-session-{turn_no}"), status=202)
                wait(turn["runId"], "completed")
                assert http("/v1/sessions/"+ms["sessionId"])["revision"] == turn_no
            http("/v1/runs", dict(sessionId=ms["sessionId"], workflow="live-agent", input={"value":"change"}, idempotencyKey="wrong-scope"), status=409)
            if os.getenv("XIN_TEST_SANDBOX") == "1":
                tool_agent = http("/v1/runs", dict(submit, workflow="command-agent", idempotencyKey="command-agent"), status=202)["runId"]
                wait(tool_agent, "completed")
                assert len(http("/v1/runs/"+tool_agent+"/trace?eventType=tool.completed")) == 1
            exhausted = http("/v1/runs", dict(submit, workflow="budget-limit", idempotencyKey="exhausted"), status=202)["runId"]
            wait(exhausted, "failed")
            assert http("/v1/runs/" + exhausted + "/usage")["calls"] == 4
            missing = http("/v1/runs", dict(submit, workflow="inference", idempotencyKey="unknown", input={"value": "fixture.missing_usage"}), status=202)["runId"]
            wait(missing, "uncertain")
            assert http("/v1/runs/" + missing + "/usage")["unsettled"] == 1
            live = http("/v1/runs", dict(submit, workflow="smoke-live", idempotencyKey="live"), status=202)["runId"]
            for _ in range(100):
                pending = http("/v1/interactions?runId=" + live)
                if pending: break
                time.sleep(.1)
            assert pending and pending[0]["description"] == "service_name:{}"
            assert http("/v1/runs/" + live + "/usage")["calls"] == 0
            decision = dict(expectedRevision=1, response="approve", idempotencyKey="live-decision")
            interaction_path = "/v1/interactions/" + pending[0]["interactionId"] + "/respond"
            http(interaction_path, decision, status=403)
            http(interaction_path, decision, token=operator)
            assert wait(live, "completed")["result"] == "xin-agent"
            interrupted = http("/v1/runs", dict(submit, workflow="smoke-live", idempotencyKey="interrupt"), status=202)["runId"]
            for _ in range(100):
                if http("/v1/interactions?runId=" + interrupted): break
                time.sleep(.1)
            assert http("/v1/interactions?runId=" + interrupted)
        proc.kill()
        proc.wait()
        # Replay the restart from a cold backup of both SQLite stores, including pending WAL files.
        restore = os.path.join(directory, "restored")
        os.mkdir(restore, 0o700)
        for f in os.listdir(env["XIN_STATE"]):
            if f in ("xin.db", "elsa.db") or f.endswith(("-wal", "-shm")):
                shutil.copy2(os.path.join(env["XIN_STATE"], f), restore)
        env["XIN_STATE"] = restore
        proc = start()
        if ai_host:
            wait(interrupted,"suspended")
            http("/v1/runs/"+interrupted+"/cancel",{})
            wait(interrupted,"cancelled")
        changed=json.loads(json.dumps(designs[0]))
        changed["rows"]=[changed["rows"][0],dict(row("replacement-text-gate","Text input","",[route("done","Done","ret")]),value=ref("ports.entry.done")),ret("ret","ports.replacement-text-gate.done")]
        changed["rows"][0]["routes"][0]["to"]="replacement-text-gate"
        pin=published[changed["id"]]
        publish_graph(changed,pin["revision"],pin["basis"])
        ws = connect()
        i = next(i for i in rpc(ws, "interaction/list") if i["runId"] == gate)
        rpc(ws, "execution/subscribe", runId=gate, afterSequence=1)
        response = dict(expectedRevision=1, response="approve", idempotencyKey="decision")
        authored = http("/v1/interactions?runId="+author_gate)[0]
        assert authored["kind"] == "confirm" and authored["authority"] == "operator"
        http("/v1/interactions/"+authored["interactionId"]+"/respond", response, status=403)
        http("/v1/interactions/"+authored["interactionId"]+"/respond", response, token=operator)
        assert wait(author_gate, "completed")["result"] == "persisted"
        newer = http("/v1/runs", dict(submit, workflow="approve-request", idempotencyKey="new-gate"), status=202)["runId"]
        wait(newer, "suspended")
        replacement_gate = http("/v1/interactions?runId="+newer)[0]
        assert replacement_gate["kind"] == "text"
        http("/v1/interactions/"+replacement_gate["interactionId"]+"/respond", dict(response, response="new reply"))
        assert wait(newer, "completed")["result"] == "new reply"
        path = "/v1/interactions/" + i["interactionId"] + "/respond"
        http(path, dict(response, expectedRevision="1"), token=operator, status=422)
        http(path, response, status=403)
        resume_start = time.monotonic()
        assert http(path, response, token=operator) == http(path, response, token=operator)
        http(path, dict(response, response="reject"), token=operator, status=409)
        assert wait(gate, "completed")["result"] is True
        print(f"resume_and_poll_seconds={time.monotonic()-resume_start:.3f}")
        measure("resumed")
        journal = http("/v1/runs/" + gate + "/events")
        assert journal[0] == first
        assert [json.loads(ws.recv())["params"] for _ in journal[1:]] == journal[1:]
        ws.close()
        for kind, value in [("choice", "first"), ("text", "written reply"), ("structured", {"summary":"Reviewed","accepted":False})]:
            run = http("/v1/runs", dict(submit, workflow=kind, idempotencyKey=kind), status=202)["runId"]
            wait(run, "suspended")
            gate_info = http("/v1/interactions?runId=" + run)[0]
            assert gate_info["kind"] == ("text" if kind=="structured" else kind), gate_info
            http("/v1/interactions/" + gate_info["interactionId"] + "/respond", dict(response, response=value))
            observed = wait(run, "completed")["result"]
            assert observed == value
        delegated = http("/v1/runs", dict(submit, workflow="delegate", idempotencyKey="remote"), status=202)["runId"]
        wait(delegated, "suspended")
        for _ in range(100):
            view = http("/v1/runs/" + delegated + "/external")
            if view["humanOnlyCheckpoint"]: break
            time.sleep(.1)
        assert view["humanOnlyCheckpoint"] == "request-1" and not view["historyComplete"]
        http("/v1/interactions/request-1/respond", response, token=operator, status=404)
        external_input = "/v1/runs/"+delegated+"/external/input"
        reply = dict(checkpoint="request-1", response="continue", idempotencyKey="external-decision")
        http(external_input, reply, token=operator, status=403)
        human_approved.set()
        http(external_input, reply, token=operator, status=409)
        reply["checkpoint"] = "request-2"
        http(external_input, reply, status=403)
        http(external_input, reply, token=operator, status=202)
        http(external_input, reply, token=operator, status=202)
        assert len(responses) == 1
        assert wait(delegated, "completed")["result"] == "verified remote result"
        assert len(set(remote_keys)) == 1 and len(remote_keys) == 2
        target = http("/v1/runs", dict(submit, workflow="wait-event", input={"value":None}, idempotencyKey="source"), status=202)["runId"]
        stopping = http("/v1/runs", dict(submit, workflow="delegate", input={"value":"cancel me"}, idempotencyKey="remote-cancel"), status=202)["runId"]
        wait(stopping, "suspended")
        stop_path = "/v1/runs/"+stopping+"/external/cancel"
        stop_key = {"idempotencyKey":"stop-remote"}
        http(stop_path, stop_key, status=403)
        http(stop_path, stop_key, token=operator, status=202)
        wait(stopping, "cancelled")
        http(stop_path, stop_key, token=operator, status=202)
        assert len(cancellations) == 1
        eid = uuid.uuid4().hex
        stamp = int(time.time())
        envelope = dict(schemaVersion=1, eventId=eid, timestamp=stamp, runId=target,
                        source="configured-source", type="input.available", payload={"value": "event input"})
        body = json.dumps(envelope).encode()
        signature = hmac.new(event_secret.encode(), f"{stamp}.{eid}.".encode() + body, hashlib.sha256).hexdigest()
        previous_signature = hmac.new(env["XIN_PREVIOUS_EVENT_SECRET"].encode(), f"{stamp}.{eid}.".encode()+body, hashlib.sha256).hexdigest()
        for sig, status in [("0"*64, 401), (signature, 202), (previous_signature, 202)]:

            request = urllib.request.Request(base + "/v1/events", data=body, headers={
                "Xin-Signature": sig, "Xin-Event-Id": eid, "Xin-Timestamp": str(stamp), "Content-Type": "application/json"})
            try:
                reply = urllib.request.urlopen(request, timeout=4)
            except urllib.error.HTTPError as exc:
                reply = exc
            with reply:
                assert reply.status == status, reply.read()
        for changes, expected in [({"source":"other-source"},422), ({"timestamp":stamp-601},401),
                                  ({"payload":{"value":"changed"}},409)]:
            variant = dict(envelope, **changes)
            serialized = json.dumps(variant).encode()
            at = str(variant["timestamp"])
            mac = hmac.new(event_secret.encode(), (at+"."+eid+".").encode()+serialized, hashlib.sha256).hexdigest()
            request = urllib.request.Request(base+"/v1/events", data=serialized, headers={
                "Xin-Event-Id":eid, "Xin-Timestamp":at, "Xin-Signature":mac, "Content-Type":"application/json"})
            try:
                reply = urllib.request.urlopen(request, timeout=4)
            except urllib.error.HTTPError as exc:
                reply = exc
            with reply:
                assert reply.status == expected, reply.read()
        for credential, expected in [(operator, 401), (runner, 401), (env["XIN_EVENT_TOKEN"], 202)]:
            request = urllib.request.Request(base + "/v1/events", data=body, headers={
                "Authorization": "Bearer " + credential, "Xin-Event-Id": eid,
                "Xin-Timestamp": str(stamp), "Content-Type": "application/json"})
            try:
                reply = urllib.request.urlopen(request, timeout=4)
            except urllib.error.HTTPError as exc:
                reply = exc
            with reply:
                assert reply.status == expected, reply.read()
        assert wait(target, "completed")["result"] == "event input"
        cancelled = http("/v1/runs", dict(submit, idempotencyKey="cancel"), status=202)["runId"]
        wait(cancelled, "suspended")
        http("/v1/runs/" + cancelled + "/cancel", {})
        wait(cancelled, "cancelled")
        print("Service smoke passed: admission, restart, independent execution, replay, approval and cancellation.")
        denied = http("/v1/runs", dict(submit, workflow="skill", input={"value": "../forbidden"}, idempotencyKey="denied-skill"), status=202)["runId"]
        wait(denied, "failed")
        metric = http("/v1/runs/"+gate+"/metrics", {"name":"reviewed_count","value":1})
        assert http("/v1/runs/"+gate+"/metrics") == [metric]
        http("/v1/runs/"+gate+"/metrics", {"name":"unbounded/name","value":1}, status=422)
        assert http("/v1/runs/"+gate+"/trace?outcome=completed")
        assert http("/v1/runs", submit, status=202)["runId"] == gate
        history_before = http("/v1/runs/"+gate+"/events")
        http("/v1/runs/"+gate+"/annotations", {"note": "reviewed"})
        assert http("/v1/runs/"+gate+"/annotations")[0]["note"] == "reviewed"
        request = urllib.request.Request(base + "/v1/runs/" + gate + "/stream", headers={"Authorization":"Bearer "+runner})
        with urllib.request.urlopen(request, timeout=5) as stream:
            events = [json.loads(line[6:]) for line in stream if line.startswith(b"data: ")]
        assert events == history_before[:len(events)] and events[-1]["type"] == "execution.completed"
        late = http("/v1/runs", dict(submit, workflow="long-trace", idempotencyKey="gap"), status=202)["runId"]
        wait(late, "completed")
        gap = http("/v1/runs/" + late + "/events", status=409)
        client = subprocess.run([sys.executable, "clients/xin.py", "--url", f"ws://127.0.0.1:{port}/v1/ws",
                                 "follow", json.dumps({"runId": late})], check=True, env=env, timeout=12,
                                text=True, capture_output=True)
        records = [json.loads(line) for line in client.stdout.splitlines()]
        sequences = [value["sequence"] for value in records if isinstance(value, dict) and "sequence" in value]
        assert sequences == list(range(1, sequences[-1]+1)) and records[-1]["state"] == "completed"
        assert gap["earliestSequence"] > 1
        assert http("/v1/runs/" + late + "/trace")[0]["sequence"] == 1
        assert http("/v1/runs/" + late + "/trace?eventType=activity.started&activityId=loop")[0]["activityId"] == "loop"
        http("/v1/history?workflow=echo&limit=33", status=422)
        http("/v1/runs/"+gate+"/events?afterSequence=99999", status=422)
        if ai_host:
            stalled = http("/v1/runs", dict(submit, workflow="inference", idempotencyKey="crash-provider", input={"value":"fixture.wait"}), status=202)["runId"]
            for _ in range(100):
                if http("/v1/runs/"+stalled+"/usage")["unsettled"]: break
                time.sleep(.1)
            assert http("/v1/runs/"+stalled+"/usage")["unsettled"] == 1
            proc.kill()
            proc.wait()
            proc = start()
            wait(stalled, "uncertain")
            assert http("/v1/runs/"+stalled+"/usage")["calls"] == 1
        # Elsa has committed completion. Fail Xin's terminal transaction independently.
        with sqlite3.connect(os.path.join(env["XIN_STATE"], "xin.db")) as connection:
            connection.execute("""CREATE TRIGGER lose_terminal BEFORE INSERT ON journal
                WHEN NEW.type='execution.completed' BEGIN SELECT RAISE(ABORT,'fault'); END;""")
        session = http("/v1/sessions", {"workflow": "echo"})["sessionId"]
        terminals = []
        for key, extra in [("standalone", {}), ("session", {"sessionId": session})]:
            body = dict(submit, workflow="echo", idempotencyKey="lost-" + key, **extra)
            rid = http("/v1/runs", body, status=202)["runId"]
            wait(rid, "uncertain")
            terminals.append(rid)
        proc.kill()
        proc.wait()
        with sqlite3.connect(os.path.join(env["XIN_STATE"], "xin.db")) as connection:
            connection.execute("DROP TRIGGER lose_terminal")
        proc = start()
        assert http(f"/v1/operator/runs/{terminals[0]}/reconcile", {}, token=operator)["state"] == "completed"
        assert http(f"/v1/operator/runs/{terminals[1]}/reconcile", {}, token=operator, status=409)["error"] == "session_recovery_required"
        assert http(f"/v1/sessions/{session}")["revision"] == 0
        assert sum(e["type"] == "execution.completed" for e in http(f"/v1/runs/{terminals[0]}/trace")) == 1
        proc.terminate()
        proc.wait(timeout=15)
        replacement = secrets.token_hex(32)
        env["XIN_RUNNER_TOKEN"] = replacement
        env["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:1"
        env["OTEL_BSP_SCHEDULE_DELAY"] = "100"
        proc = start()
        http("/v1/runs/" + gate, token=runner, status=401)
        assert http("/v1/runs/" + gate, token=replacement)["state"] == "completed"
        after_rotation = http("/v1/runs", dict(submit, workflow="echo", idempotencyKey="rotation"),
                              token=replacement, status=202)["runId"]
        for _ in range(100):
            if http("/v1/runs/" + after_rotation, token=replacement)["state"] == "completed": break
            time.sleep(.1)
        assert http("/v1/runs/" + after_rotation + "/trace", token=replacement)[-1]["type"] == "execution.completed"
        with open(f"/proc/{proc.pid}/status") as status_file:
            print("Linux process measurement:", " ".join(line.strip() for line in status_file if line.startswith(("VmHWM:", "VmRSS:"))))
    finally:
        proc.terminate()
        proc.wait(timeout=15)
        remote.shutdown()
        remote.server_close()


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as state:
        exercise(os.path.abspath(sys.argv[1]), state)
