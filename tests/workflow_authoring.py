# /// script
# dependencies = ["websocket-client==1.9.0"]
# ///
"""Exercise workflow publication and revision loops against an isolated AI fixture host."""

import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import sys
import tempfile
import time
import urllib.request
import uuid

import websocket

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "clients"))
from xin import request


def route(key, label, to, value=None):
    return dict(id=key, label=label, to=to, value=value)


def row(key, kind, text, routes):
    return dict(id=key, title=key.title(), kind=kind, text=text, routes=routes)


def reviewer():
    return dict(
        id="document-review",
        title="Document review",
        start="filename",
        rows=[
            row(
                "filename",
                "Text input",
                "Which file?",
                [route("done", "Done", "review")],
            ),
            row(
                "review",
                "Agent",
                "Review {{filename.answer}}: {{input}}",
                [route("done", "Done", "decision")],
            ),
            row(
                "decision",
                "Choice",
                "Review findings: {{review.result}}",
                [
                    route("accept", "Accept", "$finish", "{{review.result}}"),
                    route("revise", "Revise", "feedback"),
                ],
            ),
            row(
                "feedback",
                "Text input",
                "What should change?",
                [route("done", "Done", "review")],
            ),
        ],
    )


def exercise(state):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    runner, operator = secrets.token_hex(32), secrets.token_hex(32)
    env = dict(
        os.environ,
        XIN_STATE=str(state),
        XIN_PORT=str(port),
        XIN_PROVIDER="fixture",
        XIN_RUNNER_TOKEN=runner,
        XIN_OPERATOR_TOKEN=operator,
        XIN_EXAMPLE_WORKFLOWS="0",
        XIN_WORKFLOWS=str(state / "workflows"),
    )
    binary = ROOT / "src/Xin.Agent.AI/bin/Debug/net10.0/Xin.Agent.AI"

    first_binary = os.getenv("XIN_UPGRADE_FROM_BINARY")

    def start():
        nonlocal first_binary
        executable = first_binary or binary
        first_binary = None
        with (state / "service.log").open("a") as log:
            process = subprocess.Popen(
                [executable], env=env, cwd=state, stdout=log, stderr=subprocess.STDOUT
            )
        for _ in range(200):
            try:
                urllib.request.urlopen(
                    f"http://127.0.0.1:{port}/health/ready", timeout=0.3
                ).close()
                return process
            except OSError:
                if process.poll() is not None:
                    raise RuntimeError((state / "service.log").read_text())
                time.sleep(0.1)
        process.kill()
        process.wait()
        raise AssertionError("Host failed to become ready")

    proc = start()
    try:
        sockets = []

        def connect(token):
            ws = websocket.create_connection(
                f"ws://127.0.0.1:{port}/v1/ws",
                suppress_origin=True,
                header=["Authorization: Bearer " + token],
            )
            sockets.append(ws)
            request(ws, "initialize", {})
            return lambda method, **args: request(ws, method, args)

        op, run = connect(operator), connect(runner)
        assert run("workflow/list") == []
        try:
            run("workflow/manage/list")
        except ValueError as e:
            assert "operator_required" in str(e)
        else:
            raise AssertionError("Runner accessed the editor")
        graph = reviewer()
        name = graph["id"]
        draft = op("workflow/manage/save", id=name, revision=0, design=graph)
        assert (
            op("workflow/manage/check", id=name, revision=draft["revision"])["errors"]
            == []
        )
        try:
            op("workflow/manage/save", id=name, revision=0, design=graph)
        except ValueError as error:
            assert "changed" in str(error)
        else:
            raise AssertionError("A stale draft overwrote a newer save")
        invalid = reviewer()
        invalid["rows"][1]["text"] = "{{feedback.answer}}"
        invalid["id"] = "invalid-binding"
        bad = op("workflow/manage/save", id=invalid["id"], revision=0, design=invalid)
        assert any(
            "every incoming route" in e
            for e in op(
                "workflow/manage/check", id=invalid["id"], revision=bad["revision"]
            )["errors"]
        )
        op("workflow/manage/publish", id=name, revision=draft["revision"])
        session = run("session/start", workflow=name)
        rid = run(
            "run/submit",
            sessionId=session["sessionId"],
            input={"prompt": "README.md"},
            idempotencyKey="turn",
        )["runId"]
        for choice in ["Revise", "More detail", "Accept"]:
            for _ in range(160):
                decisions = run("interaction/list", runId=rid)
                pending = next((i for i in decisions if i["state"] == "pending"), None)
                if pending:
                    break
                current = run("run/get", runId=rid)
                assert current["state"] not in ("completed", "uncertain", "failed"), (
                    current,
                    run("execution/trace", runId=rid),
                )
                time.sleep(0.05)
            else:
                raise AssertionError("No pending decision")
            if choice == "More detail":
                for ws in sockets:
                    ws.close()
                sockets.clear()
                proc.terminate()
                proc.wait(timeout=20)
                proc = start()
                op, run = connect(operator), connect(runner)
                saved = run("interaction/list", runId=rid)
                assert pending["interactionId"] in [
                    i["interactionId"] for i in saved if i["state"] == "pending"
                ]
            run(
                "interaction/respond",
                interactionId=pending["interactionId"],
                expectedRevision=1,
                response=choice,
                idempotencyKey=uuid.uuid4().hex,
            )
        for _ in range(160):
            current = run("run/get", runId=rid)
            if current["state"] == "completed":
                break
            time.sleep(0.05)
        assert "More detail" in (current["result"] or ""), current
        assert (
            len(
                [
                    e
                    for e in run("execution/trace", runId=rid)
                    if e["type"] == "block.routed" and e["activityId"] == "review"
                ]
            )
            == 2
        )
        # Each admission snapshots its session. Only successful completion commits staged values.
        counter = dict(id="session-counter", title="Session counter", start="message", rows=[
            row("message", "Text input", "Turn", [route("done", "Done", "count")]),
            dict(row("count", "Set variable", "1", [route("done", "Done", "decide")]),
                 variable="counter", variableScope="session", op="add"),
            row("decide", "Choice", "Count {{vars.session.counter}}", [
                route("ok", "Keep", "$finish", "{{vars.session.counter}}"),
                route("bad", "Fail", "bad")]),
            dict(row("bad", "Set variable", "invalid", [route("done", "Done", "$finish")]),
                 variable="counter", op="add"),
        ])
        saved = op("workflow/manage/save", id=counter["id"], revision=0, design=counter)
        op("workflow/manage/publish", id=counter["id"], revision=saved["revision"])
        sid = run("session/start", workflow=counter["id"])["sessionId"]

        def counter_turn(session_id, key, number, action, restart=False):
            nonlocal op, run, proc
            submission = dict(sessionId=session_id, input={"prompt": "Count"}, idempotencyKey=key)
            rid = run("run/submit", **submission)["runId"]
            for _ in range(150):
                pending = next((q for q in run("interaction/list", runId=rid) if q["state"] == "pending"), None)
                if pending:
                    break
                time.sleep(.05)
            assert pending and pending["description"] == f"Count {number}", pending
            if restart:
                for ws in sockets:
                    ws.close()
                sockets.clear()
                proc.terminate()
                proc.wait(timeout=20)
                proc = start()
                op, run = connect(operator), connect(runner)
            if action == "cancel":
                run("run/cancel", runId=rid)
            else:
                run("interaction/respond", interactionId=pending["interactionId"], expectedRevision=1,
                    response=action, idempotencyKey=key + "-response")
            expected = {"Keep": "completed", "Fail": "failed", "cancel": "cancelled"}[action]
            for _ in range(150):
                final = run("run/get", runId=rid)
                if final["state"] == expected:
                    break
                time.sleep(.05)
            assert final["state"] == expected, final
            if action == "Keep":
                assert final["result"] == str(number), final
                assert run("run/submit", **submission)["runId"] == rid

        counter_turn(sid, "count-one", 1, "Keep", restart=True)
        counter_turn(sid, "count-fail", 2, "Fail")
        counter_turn(sid, "count-cancel", 2, "cancel")
        counter_turn(sid, "count-two", 2, "Keep")
        other_session = run("session/start", workflow=counter["id"])["sessionId"]
        counter_turn(other_session, "independent-count", 1, "Keep")
        # Both branches suspend independently. Only the join can produce a reply.
        parallel = dict(
            id="parallel-check",
            title="Parallel check",
            start="split",
            rows=[
                row(
                    "split",
                    "Parallel",
                    "",
                    [route("left", "Left", "left"), route("right", "Right", "right")],
                ),
                row(
                    "left",
                    "Text input",
                    "Documentation?",
                    [route("done", "Done", "combine")],
                ),
                row("right", "Text input", "Code?", [route("done", "Done", "combine")]),
                row(
                    "combine",
                    "Coalesce",
                    "{{left.answer}} + {{right.answer}}",
                    [route("done", "Done", "reply")],
                ),
                row(
                    "reply",
                    "Inference",
                    "{{input}}",
                    [route("done", "Done", "$finish")],
                ),
            ],
        )
        invalid_join = dict(parallel, id="ambiguous-combine", rows=[
            *parallel["rows"][:3],
            dict(parallel["rows"][3], text="{{input}} + {{right.answer}}"),
            parallel["rows"][4],
        ])
        invalid_draft = op("workflow/manage/save", id=invalid_join["id"], revision=0, design=invalid_join)
        errors = op("workflow/manage/check", id=invalid_join["id"], revision=invalid_draft["revision"])["errors"]
        assert any("two distinct named bindings" in message for message in errors), errors
        key = parallel["id"]
        d = op("workflow/manage/save", id=key, revision=0, design=parallel)
        live = op("workflow/manage/publish", id=key, revision=d["revision"])
        pr = run("run/submit", workflow=key, idempotencyKey="parallel")["runId"]
        for _ in range(120):
            pending = [
                q for q in run("interaction/list", runId=pr) if q["state"] == "pending"
            ]
            if len(pending) == 2:
                break
            time.sleep(0.05)
        assert len(pending) == 2, run("execution/trace", runId=pr)
        for q in pending:
            run(
                "interaction/respond",
                interactionId=q["interactionId"],
                expectedRevision=1,
                response=q["title"],
                idempotencyKey=q["interactionId"],
            )
        for _ in range(150):
            final = run("run/get", runId=pr)
            if final["state"] == "completed":
                break
            time.sleep(0.05)
        assert final["result"] == "fixture: Left + Right", final
        # A failed upstream leg leaves its consumer blocked; the other leg still finishes.
        failing = dict(
            id="failed-leg",
            title="Independent reviews",
            start="split",
            rows=[
                parallel["rows"][0],
                dict(
                    row(
                        "left",
                        "Set variable",
                        "invalid number",
                        [route("done", "Done", "combine")],
                    ),
                    variable="count",
                    op="add",
                ),
                parallel["rows"][2],
                *parallel["rows"][3:],
            ],
        )
        d = op("workflow/manage/save", id=failing["id"], revision=0, design=failing)
        op("workflow/manage/publish", id=failing["id"], revision=d["revision"])
        failed_run = run(
            "run/submit", workflow=failing["id"], idempotencyKey="failure"
        )["runId"]
        for _ in range(150):
            available = run("interaction/list", runId=failed_run)
            if available:
                break
            time.sleep(0.05)
        question = available[0]
        run(
            "interaction/respond",
            interactionId=question["interactionId"],
            expectedRevision=1,
            response="done",
            idempotencyKey="independent-answer",
        )
        for _ in range(150):
            failed = run("run/get", runId=failed_run)
            if failed["state"] == "failed":
                break
            time.sleep(0.05)
        assert failed["state"] == "failed", failed
        assert run("usage/get", runId=failed_run)["calls"] == 0
        trace = run("execution/trace", runId=failed_run)
        assert any(
            e["type"] == "block.failed" and e["activityId"] == "left" for e in trace
        )
        assert any(
            e["type"] == "block.blocked" and e["activityId"] == "combine" for e in trace
        )
        assert any(
            e["type"] == "block.routed" and e["activityId"] == "right" for e in trace
        )
        sample = state / "workflows" / "chat.json"
        sample.write_bytes((ROOT / "examples/ai-workflows/chat.json").read_bytes())
        assert "chat" in op("workflow/manage/list")["workflows"]
        # Invalid disk updates retain the last good definition; removal hides it.
        path = state / "workflows" / (key + ".json")
        body = path.read_text()
        path.write_text("{")
        assert any(w["name"] == key for w in run("workflow/list"))
        assert op("workflow/manage/list")["diagnostics"]
        path.write_text(body.replace("Parallel check", "Edited on server"))
        refreshed = op("workflow/manage/get", id=key)
        assert refreshed["published"] != live["basis"]
        try:
            op(
                "workflow/manage/publish",
                id=key,
                revision=live["revision"],
                published=live["basis"],
            )
        except ValueError as e:
            assert "changed" in str(e)
        else:
            raise AssertionError("File edit was overwritten")
        path.write_text(body)
        op(
            "workflow/manage/unpublish",
            id=key,
            revision=live["revision"],
            published=live["basis"],
        )
        assert not any(w["name"] == key for w in run("workflow/list"))
        assert op("workflow/manage/get", id=key)["draft"]
        counter = json.loads((ROOT / "examples/typed-workflows/counter.json").read_text())
        counter_id = counter["id"]
        counter["rows"][0]["value"]["value"] = "1"
        revision = op("workflow/manage/save", id=counter_id, revision=0, design=counter)["revision"]
        errors = op("workflow/manage/check", id=counter_id, revision=revision)["errors"]
        assert any("integer" in e and "increment" in e for e in errors), errors
        counter["rows"][0]["value"]["value"] = 1
        revision = op("workflow/manage/save", id=counter_id, revision=revision, dataVersion=2, design=counter)["revision"]
        assert not op("workflow/manage/check", id=counter_id, revision=revision)["errors"]
        op("workflow/manage/publish", id=counter_id, revision=revision)
        counter_run = run("run/submit", workflow=counter_id, idempotencyKey="counter")
        for _ in range(200):
            counter_run = run("run/get", runId=counter_run["runId"])
            if counter_run["state"] not in ("queued", "running"):
                break
            time.sleep(0.05)
        assert counter_run.get("result") == 3, (counter_run, run("execution/trace", runId=counter_run["runId"]))
        visits = run("execution/blocks", runId=counter_run["runId"])
        assert [v["output"] for v in visits if v["block"] == "increment"] == [1, 2, 3], visits
        assert all(isinstance(v["output"], bool) for v in visits if v["block"] == "threshold"), visits
        examples = ROOT / "examples/typed-workflows"

        def findings_for(design):
            rev = op("workflow/manage/save", id=design["id"], revision=0, design=design)["revision"]
            return op("workflow/manage/check", id=design["id"], revision=rev)["errors"]

        # Both arms can run before the join. Their increments must not race.
        fork = dict(id="typed-fork", title="Typed parallel writes", start="split", data=counter["data"],
                    rows=[parallel["rows"][0], *[
                        dict(counter["rows"][0], id=arm, routes=[route("done","Done","join")])
                        for arm in ("left","right")],
                        dict(counter["rows"][0], id="join", routes=[route("done","Done","$finish")])])
        assert any("Concurrent" in issue for issue in findings_for(fork))
        uninitialised = json.loads(json.dumps(counter))
        uninitialised["id"] = "uninitialised-counter"
        del uninitialised["data"]["variables"][0]["initialValue"]
        assert any("initialised" in issue for issue in findings_for(uninitialised))

        def publish_typed(graph):
            key = graph["id"]
            revision = op("workflow/manage/save", id=key, revision=0, design=graph)["revision"]
            findings = op("workflow/manage/check", id=key, revision=revision)["errors"]
            assert not findings, findings
            op("workflow/manage/publish", id=key, revision=revision)

        def await_state(rid, expected):
            for _ in range(200):
                current = run("run/get", runId=rid)
                if current["state"] == expected:
                    return current
                assert current["state"] not in ("completed", "failed", "uncertain"), current
                time.sleep(0.05)
            raise AssertionError((rid, expected))

        # Explicit boundaries reuse ordinary callable admission and typed results.
        for kind, value in [("integer",42),("string","[1,2]"),("boolean",False),("null",None),("object",{"task":"Review"}),("array",[1,2])]:
            schema={"type":kind}
            if kind == "array": schema["items"]={"type":"integer"}
            boundary=dict(id="boundary-"+kind,title="Explicit boundary",start="entry",
                data=dict(version=2,variables=[],result=schema),
                callable=dict(description="Return a typed value",input=dict(type="schema",contract=schema),output=dict(type="schema",contract=schema),grants=[]),
                rows=[dict(id="entry",title="Workflow input",kind="Workflow Input",text="",routes=[route("done","Continue","ret")]),
                    dict(id="ret",title="Return value",kind="Return",text="",value={"kind":"reference","source":"ports.entry.done"},routes=[route("done","Done","$finish")])])
            publish_typed(boundary)
            rid=run("run/submit",workflow=boundary["id"],input={"value":value},idempotencyKey="boundary-"+kind)["runId"]
            assert await_state(rid,"completed")["result"] == value
        pinned=op("workflow/manage/get",id="boundary-integer")["published"]
        caller=dict(id="boundary-caller",title="Call explicit boundary",start="call",
            data=dict(version=2,variables=[],result={"type":"integer"}),
            rows=[dict(id="call",title="Call",kind="Call workflow",text="",tools=["workflow:boundary-integer@"+pinned],
                value={"kind":"literal","value":7},routes=[route("done","Done","$finish")])])
        publish_typed(caller)
        rid=run("run/submit",workflow=caller["id"],idempotencyKey="boundary-call")["runId"]
        assert await_state(rid,"completed")["result"] == 7

        waiting = dict(id="boundary-wait",title="Suspended explicit boundary",start="entry",
            data=dict(version=2,variables=[],result={"type":"integer"}),
            callable=dict(description="Return admitted input after a question",input=dict(type="schema",contract={"type":"integer"}),output=dict(type="schema",contract={"type":"integer"}),grants=[]),
            rows=[dict(id="entry",title="Input",kind="Workflow Input",text="",routes=[route("done","Continue","question")]),
                dict(id="question",title="Continue?",kind="Text input",text="Input was {{ports.entry.done}}",routes=[route("done","Continue","ret")]),
                dict(id="ret",title="Return",kind="Return",text="",value={"kind":"reference","source":"ports.entry.done"},routes=[route("done","Done","$finish")])])
        publish_typed(waiting)
        caller["id"]="boundary-wait-caller"
        caller["rows"][0]["tools"]=["workflow:boundary-wait@"+op("workflow/manage/get",id=waiting["id"])["published"]]
        publish_typed(caller)
        rid=run("run/submit",workflow=caller["id"],idempotencyKey="boundary-wait-call")["runId"]
        await_state(rid,"suspended")
        for _ in range(200):
            questions=run("interaction/list",runId=rid)
            if questions: break
            time.sleep(0.05)
        assert questions, "Child did not present its question"
        question=questions[0]
        assert question["description"] == "Input was 7"
        for ws in sockets: ws.close()
        sockets.clear()
        proc.kill()
        proc.wait(timeout=20)
        proc=start()
        op,run=connect(operator),connect(runner)
        assert run("interaction/list",runId=rid)[0]["description"] == question["description"]
        run("interaction/respond",interactionId=question["interactionId"],expectedRevision=1,idempotencyKey="boundary-answer",response="Continue")
        assert await_state(rid,"completed")["result"] == 7

        # Independent literal option contracts and stable IDs survive a suspended restart.
        choice = dict(id="typed-choice-ports", title="Typed choices", start="seed",
            data=dict(version=2, variables=[dict(name="count", scope="run", schema={"type":"integer"})], result={"type":"integer"}),
            rows=[dict(id="seed", title="Start", kind="Set variable", text="", variable="count", op="set",
                value={"kind":"literal","value":0}, routes=[route("done","Continue","choose")]),
                dict(id="choose", title="Choose", kind="Choice", text="Choose an option", routes=[
                    dict(id="count", label="Forty two", to="assign", output={"schema":{"type":"integer"},"value":42}),
                    dict(id="skip", label="No value", to="$finish", output={"schema":{"type":"null"},"value":None},
                        **{"return":{"kind":"literal","value":0}})]),
                dict(id="assign", title="Use count", kind="Set variable", text="", variable="count", op="set",
                    value={"kind":"reference","source":"ports.choose.count"},routes=[route("done","Done","$finish")])])
        publish_typed(choice)
        for option, expected in [("count",42),("skip",0)]:
            rid = run("run/submit",workflow=choice["id"],idempotencyKey="choice-"+option)["runId"]
            await_state(rid,"suspended")
            question = run("interaction/list",runId=rid)[0]
            assert question["options"] == ["count","skip"]
            assert question["optionDescriptors"] == [{"id":"count","label":"Forty two"},{"id":"skip","label":"No value"}]
            if option == "count":
                for ws in sockets: ws.close()
                sockets.clear()
                proc.kill()
                proc.wait(timeout=20)
                proc = start()
                op, run = connect(operator), connect(runner)
                assert run("interaction/list",runId=rid)[0]["optionDescriptors"] == question["optionDescriptors"]
            response = dict(interactionId=question["interactionId"],expectedRevision=1,idempotencyKey="choose-"+option)
            try: run("interaction/respond",response="Forty two",**response)
            except ValueError: pass
            else: raise AssertionError("A display label was accepted as a stable option ID")
            run("interaction/respond",response=option,**response)
            assert await_state(rid,"completed")["result"] == expected
        wrong_choice = json.loads(json.dumps(choice))
        wrong_choice["id"] = "bad-choice-port"
        wrong_choice["rows"][2]["value"]["source"] = "ports.choose.skip"
        assert any("not available" in error for error in findings_for(wrong_choice))

        bounded = json.loads((examples / "bounded-comparison.json").read_text())
        publish_typed(bounded)
        rid = run("run/submit", workflow=bounded["id"], idempotencyKey="bounded")[
            "runId"
        ]
        assert await_state(rid, "completed")["result"] is False
        bounded["id"] = "invalid-assignment"
        bounded["rows"][0].update(
            kind="Set variable",
            op="set",
            variable="count",
            value={"kind": "literal", "value": 20},
            routes=[route("done", "Done", "$finish")],
        )
        del bounded["rows"][0]["right"]
        assert any("constraints" in e for e in findings_for(bounded))
        for comparison, expected in (("isNull", True), ("isNotNull", False)):
            check = json.loads((examples / "bounded-comparison.json").read_text())
            check["id"] = "nullable-" + comparison
            check["data"]["variables"][0].update(
                schema={"type": ["integer", "null"]}, initialValue=None
            )
            check["rows"][0]["op"] = comparison
            del check["rows"][0]["right"]
            publish_typed(check)
            rid = run("run/submit", workflow=check["id"], idempotencyKey=comparison)[
                "runId"
            ]
            assert await_state(rid, "completed")["result"] is expected
        optional = json.loads((examples / "optional-summary.json").read_text())
        for kind, result_type, cases in [
            (
                "coalesce",
                "string",
                [
                    (None, "No summary available"),
                    ({}, "No summary available"),
                    ({"summary": None}, "No summary available"),
                    ({"summary": "present"}, "present"),
                ],
            ),
            ("has", "boolean", [(None, False), ({}, False), ({"summary": None}, True)]),
            (
                "safe",
                ["string", "null"],
                [
                    (None, None),
                    ({}, None),
                    ({"summary": None}, None),
                    ({"summary": "present"}, "present"),
                ],
            ),
            ("require", "string", [({}, None), ({"summary": "present"}, "present")]),
        ]:
            graph = json.loads(json.dumps(optional))
            graph["id"] = "optional-" + kind
            field = graph["rows"][0]["value"]
            field["kind"] = kind
            if kind != "coalesce":
                del field["fallback"]
            for schema in (
                graph["data"]["result"],
                graph["data"]["variables"][0]["schema"],
                graph["callable"]["output"]["contract"],
            ):
                schema["type"] = result_type
            publish_typed(graph)
            for i, (value, expected) in enumerate(cases):
                rid = run(
                    "run/submit",
                    workflow=graph["id"],
                    input={"value": value},
                    idempotencyKey=kind + str(i),
                )["runId"]
                assert (
                    await_state(
                        rid,
                        "failed"
                        if kind == "require" and expected is None
                        else "completed",
                    )["result"]
                    == expected
                )
        invalid_fallback = json.loads(json.dumps(optional))
        invalid_fallback["id"] = "wrong-fallback"
        invalid_fallback["rows"][0]["value"]["fallback"] = {
            "kind": "literal",
            "value": False,
        }
        assert any("fallback" in e for e in findings_for(invalid_fallback))
        retry = json.loads((examples / "retry-count-input.json").read_text())
        publish_typed(retry)
        rid = run(
            "run/submit",
            workflow=retry["id"],
            input={"prompt": "invalid"},
            idempotencyKey="retry-convert",
        )["runId"]
        await_state(rid, "suspended")
        question = run("interaction/list", runId=rid)[0]
        run(
            "interaction/respond",
            interactionId=question["interactionId"],
            expectedRevision=1,
            idempotencyKey="corrected",
            response="8",
        )
        assert await_state(rid, "completed")["result"] == 9
        retry["id"] = "failure-cannot-read-result"
        retry["rows"][1]["routes"][-1].update(
            to="$finish", **{"return": {"kind": "reference", "source": "parse"}}
        )
        assert any("not available" in e for e in findings_for(retry))
        fork_recovery = dict(
            id="parallel-recovery",
            title="One arm handles a conversion failure",
            start="split",
            data=dict(
                version=2,
                result={"type": "integer"},
                variables=[
                    dict(name=name, scope="run", schema={"type": "integer"})
                    for name in ("count", "other", "reply")
                ],
            ),
            rows=[
                parallel["rows"][0],
                dict(
                    retry["rows"][1],
                    id="left",
                    value={
                        "kind": "convert",
                        "to": "integer",
                        "from": {"kind": "literal", "value": "bad"},
                    },
                    routes=[
                        route("done", "Done", "join"),
                        route("failed", "Failed", "fallback"),
                    ],
                ),
                dict(
                    retry["rows"][1],
                    id="fallback",
                    value={"kind": "literal", "value": 7},
                    routes=[route("done", "Done", "join")],
                ),
                dict(
                    retry["rows"][1],
                    id="right",
                    variable="other",
                    value={"kind": "literal", "value": 1},
                    routes=[route("done", "Done", "join")],
                ),
                dict(
                    retry["rows"][1],
                    id="join",
                    variable="reply",
                    value={"kind": "reference", "source": "vars.count"},
                    routes=[route("done", "Done", "$finish")],
                ),
            ],
        )
        publish_typed(fork_recovery)
        rid = run(
            "run/submit",
            workflow=fork_recovery["id"],
            idempotencyKey="parallel-recovery",
        )["runId"]
        assert await_state(rid,"completed")["result"] == 7
        local = json.loads((examples / "local-review.json").read_text())
        publish_typed(local)
        payload = {"accepted": False, "summary":"", "findings":["needs review"]}
        result = run("run/submit", workflow=local["id"], input={"value":payload}, idempotencyKey="local")
        assert await_state(result["runId"], "completed")["result"] == payload
        assert not run("type/list")
        convert = json.loads((examples / "convert-count.json").read_text())
        publish_typed(convert)
        for text, expected in [("42",43),("hello",None)]:
            result = run("run/submit", workflow=convert["id"], input={"prompt":text}, idempotencyKey="convert-"+text)
            final = await_state(result["runId"], "completed" if expected else "failed")
            assert final["result"] == expected

        definition = json.loads((examples / "review-result.json").read_text())
        assert op("type/register", **definition)["revision"] == 1
        answer_type = {"$ref":"global:ReviewResult"}
        graph = dict(id="typed-resume", title="Typed session recovery", start="increment",
            data=dict(version=2, variables=[dict(name="visits",scope="session",schema={"type":"integer"},initialValue=0)],
                result={"type":"integer"}),
            rows=[dict(id="increment", title="Count", kind="Set variable", text="", variable="visits",variableScope="session",op="add",
                value={"kind":"literal","value":1},routes=[route("done","Continue","question")]),
                dict(id="question", title="Review?",kind="Text input",text="Review visit {{vars.session.visits}}",responseSchema=answer_type,
                    routes=[dict(id="done",label="Done",to="$finish",**{"return":{"kind":"reference","source":"vars.session.visits"}})])])
        publish_typed(graph)
        turns = run("session/start", workflow=graph["id"])
        for turn in (1,2):
            rid = run("run/submit",sessionId=turns["sessionId"],idempotencyKey="typed-session-"+str(turn))["runId"]
            await_state(rid,"suspended")
            question = run("interaction/list",runId=rid)[0]
            assert question["responseSchema"] == definition["schema"]
            if turn == 1:
                assert op("type/register",id="ReviewResult",description="Changed",schema={"type":"boolean"})["revision"] == 2
                for ws in sockets: ws.close()
                sockets.clear()
                proc.kill()
                proc.wait(timeout=20)
                proc = start()
                op, run = connect(operator), connect(runner)
            response = dict(interactionId=question["interactionId"],expectedRevision=1,idempotencyKey="answer"+str(turn))
            try: run("interaction/respond",response=True,**response)
            except ValueError: pass
            else: raise AssertionError("Recovered session used the new global revision")
            run("interaction/respond",response=payload,**response)
            assert await_state(rid,"completed")["result"] == turn
        # A session pins its version even after an operator unpublishes it.
        pub = op("workflow/manage/get", id=name)
        op(
            "workflow/manage/unpublish",
            id=name,
            revision=pub["draft"]["revision"],
            published=pub["published"],
        )
        assert (
            run(
                "run/submit",
                sessionId=session["sessionId"],
                input={"prompt": "next"},
                idempotencyKey="next",
            )["workflowVersion"]
            == session["workflowVersion"]
        )
    finally:
        for ws in locals().get("sockets", []):
            ws.close()
        proc.terminate()
        proc.wait(timeout=20)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as state:
        exercise(Path(state))
    print("Workflow authoring acceptance passed")
