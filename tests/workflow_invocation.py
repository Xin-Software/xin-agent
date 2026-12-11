# /// script
# dependencies = ["websocket-client==1.9.0"]
# ///
"""Exercise durable direct calls and model-proposed calls across a real service restart."""

from contextlib import contextmanager
import json
import os
from pathlib import Path
import secrets
import sqlite3
import socket
import subprocess
import tempfile
import time

import websocket
from workflow_authoring import ROOT, request, route, row


@contextmanager
def host(state, ai, *, binary=None, args=(), crashed=False):
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        port = listener.getsockname()[1]
    token = secrets.token_hex(32)
    app = "Xin.Agent.AI" if ai else "Xin.Agent.Service"
    binary = binary or ROOT / f"src/{app}/bin/Debug/net10.0/{app}"
    env = {
        key: os.environ[key]
        for key in ("PATH", "HOME", "DOTNET_ROOT")
        if key in os.environ
    }
    env.update(
        XIN_STATE=str(state),
        XIN_PORT=str(port),
        XIN_OPERATOR_TOKEN=token,
        XIN_RUNNER_TOKEN=secrets.token_hex(32),
        XIN_PROVIDER="fixture",
        XIN_EXECUTION_SLOTS="1",
        XIN_WORKFLOW_CACHE_ENTRIES="1",
    )
    with (state / "service.log").open("a") as log:
        proc = subprocess.Popen([binary, *args], env=env, cwd=state, stdout=log, stderr=log)
    try:
        for _ in range(200):
            try:
                ws = websocket.create_connection(
                    f"ws://127.0.0.1:{port}/v1/ws",
                    suppress_origin=True,
                    header=["Authorization: Bearer " + token],
                )
                break
            except (OSError, websocket.WebSocketBadStatusException):
                if proc.poll() is not None:
                    raise RuntimeError((state / "service.log").read_text()[-3000:])
                time.sleep(0.05)
        else:
            raise TimeoutError("startup")
        try:
            request(ws, "initialize", {})
            yield lambda method, **params: request(ws, method, params)
        finally:
            ws.close()
    finally:
        if crashed:
            try:
                assert proc.wait(timeout=12) == -9
            finally:
                proc.kill()
                proc.wait()
        else:
            proc.kill()
            proc.wait()


def publish(api, graph, revision=0):
    basis = (
        api("workflow/manage/get", id=graph["id"])["published"] if revision else None
    )
    saved = api(
        "workflow/manage/save",
        id=graph["id"],
        revision=revision,
        published=basis,
        design=graph,
        **({"dataVersion": 2} if graph.get("data") else {}),
    )
    errors = api(
        "workflow/manage/check",
        id=graph["id"],
        revision=saved["revision"],
        published=basis,
    )["errors"]
    assert not errors, errors
    return api(
        "workflow/manage/publish",
        id=graph["id"],
        revision=saved["revision"],
        published=basis,
    )


def waiting(api, rid):
    for _ in range(240):
        requests = [
            q for q in api("interaction/list", runId=rid) if q["state"] == "pending"
        ]
        if requests:
            return requests[0]
        current = api("run/get", runId=rid)
        assert current["state"] not in (
            "failed",
            "uncertain",
            "completed",
            "interrupted",
        ), (current, api("execution/trace", runId=rid))
        time.sleep(0.05)
    raise AssertionError(
        (
            "missing prompt",
            api("run/get", runId=rid),
            api("execution/children", runId=rid),
        )
    )


def finish(api, rid, state="completed"):
    for _ in range(240):
        current = api("run/get", runId=rid)
        if current["state"] not in (
            "queued",
            "running",
            "resuming",
            "suspended",
            "cancelling",
        ):
            assert current["state"] == state, (
                current,
                api("execution/trace", runId=rid),
            )
            return current
        time.sleep(0.05)
    raise AssertionError(("timeout", current))


def text(key, target):
    return row(key, "Text input", "Enter text", [route("done", "Done", target)])


def exercise(directory, kind, *, crash=False, typed=False):
    ai = kind != "Call workflow"
    with host(directory, ai, binary=os.getenv("XIN_UPGRADE_FROM_BINARY" if ai else "XIN_UPGRADE_FROM_CORE_BINARY")) as api:
        graph = dict(
            id="review",
            title="Review",
            start="message",
            rows=[text("message", "reviewer"), text("reviewer", "$finish")],
            callable=dict(
                description="Ask a reviewer",
                input=dict(type="string"),
                output=dict(type="string"),
                grants=[],
            ),
        )
        saved = publish(api, graph)
        binding = "workflow:review@" + saved["basis"]
        assert binding in api("workflow/manage/list")["tools"]
        call = row(
            "invoke", kind, "{{message.answer}}", [route("done", "Done", "$finish")]
        )
        call["tools"] = [binding]
        parent = dict(id="parent", title="Parent", start="message", rows=[text("message", "invoke"), call])
        if typed:
            parent["data"] = dict(version=2, variables=[], result={"type":"string"})
            call.update(text="", value={"kind":"reference", "source":"message"})
            call["routes"].append(dict(id="failed", label="Failed", to="$finish",
                **{"return": {"kind":"reference", "source":"failure.invoke.code"}}))
        publish(api, parent)
        rid = api(
            "run/submit",
            workflow="parent",
            input={"prompt": "Question"},
            idempotencyKey="first",
        )["runId"]
        prompt = waiting(api, rid)
        (child,) = api("execution/children", runId=rid)
        assert child["child"] == prompt["runId"] and child["root"] == rid
        assert (
            child["state"] == "suspended"
            and api("run/get", runId=child["child"])["workflowVersion"]
            == saved["basis"]
        )
        graph["title"] = "New version"
        updated = publish(api, graph, saved["revision"])
        assert updated["basis"] != saved["basis"]
        if kind == "Call workflow":
            for revision_index in range(6):
                graph["title"] = f"Review revision {revision_index}"
                updated = publish(api, graph, updated["revision"])
            historical = api("workflow/manage/revision", id=graph["id"], version=saved["basis"])
            assert historical["design"]["title"] != graph["title"]

        if typed:
            interrupted = api("run/submit", workflow="parent", input={"prompt":"Interrupted"},
                              idempotencyKey="interrupted-child")["runId"]
            interrupted_child = waiting(api, interrupted)["runId"]

    if typed:
        # Inject a settled interrupted receipt at the durable delivery boundary with the host offline.
        with sqlite3.connect(directory / "xin.db") as db:
            db.execute("UPDATE runs SET state='interrupted' WHERE id=?", (interrupted_child,))
            db.execute("UPDATE block_questions SET state='invalidated' WHERE run=?", (interrupted_child,))
            db.execute("UPDATE runs SET state='resuming' WHERE id=?", (interrupted,))
    if crash:
        probe = ROOT / "tests/qualification/ModuleAuthoring/bin/Debug/net10.0/ModuleAuthoring"
        with host(directory, False, binary=probe, args=["--crash-delivery"], crashed=True) as api:
            api("interaction/respond", interactionId=prompt["interactionId"], expectedRevision=1,
                response="Approved", idempotencyKey="answer")
        with sqlite3.connect(directory / "xin.db") as db:
            (delivery,) = db.execute("SELECT bookmark,visit,consumed FROM invocations WHERE parent=?", (rid,)).fetchall()
            assert delivery[2] == 1
        with sqlite3.connect(directory / "elsa.db") as db:
            assert db.execute("SELECT Id,ActivityInstanceId FROM Bookmarks WHERE WorkflowInstanceId=?", (rid,)).fetchall() == [delivery[:2]]
        with host(directory, False) as api:
            recovered = finish(api, rid, "uncertain")
            assert recovered.get("result") is None
            assert api("run/submit", workflow="parent", input={"prompt": "Question"}, idempotencyKey="first")["runId"] == rid
            (receipt,) = api("execution/children", runId=rid)
            assert receipt["state"] == "completed" and receipt["output"] == "Approved"
            with sqlite3.connect(directory / "xin.db") as db:
                assert db.execute("SELECT count(*) FROM journal WHERE run=? AND type='invocation.delivered'", (rid,)).fetchone() == (1,)
                assert db.execute("PRAGMA foreign_key_check").fetchall() == []
        return
    with host(directory, ai) as api:
        if typed:
            assert finish(api, interrupted, "uncertain").get("result") is None
            edge, = api("execution/children", runId=interrupted)
            assert edge["child"] == interrupted_child and edge["state"] == "interrupted"
        assert waiting(api, rid)["interactionId"] == prompt["interactionId"]
        api(
            "interaction/respond",
            interactionId=prompt["interactionId"],
            expectedRevision=1,
            response="Approved",
            idempotencyKey="answer",
        )
        completed = finish(api, rid)
        assert completed["result"] == "Approved", completed
        assert (
            api("usage/get", runId=rid)["calls"]
            == {"Call workflow": 0, "Inference": 1, "Agent": 2}[kind]
        )
        (child,) = api("execution/children", runId=rid)
        assert all(
            e["traceId"] == rid for e in api("execution/trace", runId=child["child"])
        )
        assert child["output"] == "Approved" and child["state"] == "completed"
        with sqlite3.connect(directory / "elsa.db") as db:
            assert db.execute("SELECT Id FROM WorkflowInstances WHERE ParentWorkflowInstanceId=?", (rid,)).fetchall() == [(child["child"],)]
        other = api(
            "run/submit",
            workflow="parent",
            input={"prompt": "Question"},
            idempotencyKey="cancel",
        )["runId"]
        waiting(api, other)
        api("run/cancel", runId=other)
        finish(api, other, "cancelled")
        (descendant,) = api("execution/children", runId=other)
        finish(api, descendant["child"], "cancelled")
        if kind == "Call workflow" or typed:
            revoked = api(
                "run/submit",
                workflow="parent",
                input={"prompt": "Question"},
                idempotencyKey="revoked",
            )["runId"]
            request = waiting(api, revoked)
            del graph["callable"]
            publish(api, graph, updated["revision"])
            assert not any(
                resource["type"] == "workflow" for resource in api("resource/list")
            )
            api(
                "interaction/respond",
                interactionId=request["interactionId"],
                response="Approved",
                expectedRevision=1,
                idempotencyKey="revoked-answer",
            )
            finish(api, revoked, "uncertain")
            assert api("run/get", runId=request["runId"])["state"] == "uncertain"


def agent_failures(directory):
    with host(directory, True) as api:
        for invalid_output in (False, True):
            child_id = "bad-output" if invalid_output else "failed-child"
            calculation = dict(row("calculate", "Set variable", "oops", [route("done", "Done", "$finish")]),
                               variable="count", op="add")
            child = dict(id=child_id, title=child_id, start="message",
                         rows=[text("message", "$finish")] if invalid_output else [text("message", "calculate"), calculation],
                         callable=dict(description="Process input", input=dict(type="string"),
                                       output=dict(type="number" if invalid_output else "string"), grants=[]))
            version = publish(api, child)["basis"]
            agent = dict(row("agent", "Agent", "{{message.answer}}", [route("done", "Done", "$finish")]),
                         tools=[f"workflow:{child_id}@{version}"])
            parent_id = "parent-" + child_id
            publish(api, dict(id=parent_id, title=parent_id, start="message", rows=[text("message", "agent"), agent]))
            rid = api("run/submit", workflow=parent_id, input={"prompt":"question"}, idempotencyKey=parent_id)["runId"]
            result = finish(api, rid, "failed" if invalid_output else "completed")
            (receipt,) = api("execution/children", runId=rid)
            assert receipt["state"] == "failed"
            assert api("usage/get", runId=rid)["calls"] == (1 if invalid_output else 2)
            if not invalid_output:
                assert "child_failed" in result["result"]
            # A single-turn typed Inference can recover either child failure through an ordinary edge.
            infer = dict(id="infer", title="Infer", kind="Inference", text="", tools=agent["tools"],
                         value=dict(kind="literal", value="question"), routes=[
                             dict(id="done", label="Done", to="$finish", **{"return":dict(kind="literal", value="unexpected")}),
                             dict(id="failed", label="Failed", to="$finish", **{"return":dict(kind="reference", source="failure.infer.code")})])
            if invalid_output:
                infer["responseSchema"] = {"type": "number"}
            parent_id = "infer-" + child_id
            publish(api, dict(id=parent_id, title=parent_id, start="infer", rows=[infer],
                              data=dict(version=2, variables=[], result={"type":"string"})))
            rid = api("run/submit", workflow=parent_id, idempotencyKey=parent_id)["runId"]
            assert finish(api, rid)["result"] == "child_failed"
            assert api("usage/get", runId=rid)["calls"] == 1



def parallel_and_faults(directory):
    with host(directory, False) as api:
        child = dict(
            id="reader",
            title="Reader",
            start="message",
            rows=[text("message", "input2"), text("input2", "$finish")],
            callable=dict(
                description="Ask for input",
                input=dict(type="string"),
                output=dict(type="string"),
                grants=[],
            ),
        )
        version = publish(api, child)["basis"]
        binding = "workflow:reader@" + version

        def leg(name, destination):
            block = row(
                name,
                "Call workflow",
                "{{message.answer}}",
                [route("done", "Done", destination)],
            )
            block["tools"] = [binding]
            return block

        graph = dict(
            id="pair",
            title="Pair",
            start="message",
            rows=[
                text("message", "fork"),
                row(
                    "fork",
                    "Parallel",
                    "",
                    [route("one", "One", "left"), route("two", "Two", "right")],
                ),
                leg("left", "join"),
                leg("right", "join"),
                dict(
                    row(
                        "join",
                        "Set variable",
                        "{{left.result}} / {{right.result}}",
                        [route("done", "Done", "$finish")],
                    ),
                    op="set",
                    variable="combined",
                ),
            ],
        )
        graph["callable"] = dict(child["callable"], grants=["workflow/reader"])
        pair_version = publish(api, graph)["basis"]
        invoke_pair = dict(leg("pair", "$finish"), tools=["workflow:pair@" + pair_version])
        publish(api, dict(id="nested", title="Nested", start="message", rows=[text("message", "pair"), invoke_pair]))
        rid = api(
            "run/submit",
            workflow="nested",
            input={"prompt": "input"},
            idempotencyKey="parallel",
        )["runId"]
        for _ in range(200):
            prompts = [
                q for q in api("interaction/list", runId=rid) if q["state"] == "pending"
            ]
            if len(prompts) == 2:
                break
            time.sleep(0.05)
        assert len(prompts) == 2, api("execution/children", runId=rid)
        (pair,) = api("execution/children", runId=rid)
        branches = api("execution/children", runId=pair["child"])
        assert {edge["child"] for edge in branches} == {q["runId"] for q in prompts}
        assert all(edge["root"] == rid and edge["parent"] == pair["child"] for edge in branches)
    with host(directory, False) as api:
        for q, answer in zip(prompts, ["first", "second"]):
            api(
                "interaction/respond",
                interactionId=q["interactionId"],
                response=answer,
                expectedRevision=1,
                idempotencyKey="answer-" + answer,
            )
        result = finish(api, rid)["result"]
        assert set(result.split(" / ")) == {"first", "second"}
        # The native adapter can bind the same published revision. After the child finishes,
        # the sequence reaches an independent human gate in the parent.
        native = json.loads(
            (ROOT / "src/Xin.Agent.Hosting/Definitions/text.json").read_text()
        )
        native.update(id="native-parent", definitionId="native-parent")
        native["root"]["activities"].insert(
            0,
            dict(
                type="Xin.InvokePinned",
                version=1,
                id="call",
                definitionVersion=dict(
                    typeName="String", expression=dict(type="Literal", value=version)
                ),
            ),
        )
        (directory / "workflows" / "native-parent.json").write_text(json.dumps(native))
        for _ in range(60):
            if any(w["name"] == "native-parent" for w in api("workflow/list")):
                break
            time.sleep(0.05)
        native_run = api(
            "run/submit",
            workflow="native-parent",
            input={"prompt": "first"},
            idempotencyKey="native",
        )["runId"]
        for is_parent in [False, True]:
            question = waiting(api, native_run)
            assert (question["runId"] == native_run) == is_parent
            api(
                "interaction/respond",
                interactionId=question["interactionId"],
                expectedRevision=1,
                response="answer",
                idempotencyKey=question["interactionId"],
            )
        finish(api, native_run)
        # A denied branch cannot borrow invoke authority from a sibling.
        denied_entry = text("message", "left")
        denied_entry["routes"][0]["grants"] = []
        publish(
            api,
            dict(
                id="denied",
                title="Denied",
                start="message",
                rows=[denied_entry, leg("left", "$finish")],
            ),
        )
        denied = api(
            "run/submit",
            workflow="denied",
            input={"prompt": "input"},
            idempotencyKey="denied",
        )["runId"]
        finish(api, denied, "failed")
        assert not api("execution/children", runId=denied)
        # Independent SQLite failure after Elsa persists the wait and before admission is armed.
        with sqlite3.connect(directory / "xin.db") as db:
            db.execute(
                "CREATE TRIGGER stop_dispatch BEFORE UPDATE OF armed ON invocations WHEN NEW.armed=1 BEGIN SELECT RAISE(ABORT,'injected'); END;"
            )
        lost = api(
            "run/submit",
            workflow="pair",
            input={"prompt": "input"},
            idempotencyKey="rollback",
        )["runId"]
        finish(api, lost, "uncertain")
        children = api("execution/children", runId=lost)
        assert len(children) == 2 and all(c["state"] == "cancelled" for c in children)
        with sqlite3.connect(directory / "xin.db") as db:
            db.execute("DROP TRIGGER stop_dispatch")
    with host(directory, False) as api:
        assert (
            api(
                "run/submit",
                workflow="pair",
                input={"prompt": "input"},
                idempotencyKey="rollback",
            )["runId"]
            == lost
        )
        assert len(api("execution/children", runId=lost)) == 2


if __name__ == "__main__":
    for kind in ("Call workflow", "Inference", "Agent"):
        with tempfile.TemporaryDirectory() as temp:
            exercise(Path(temp), kind)
        print(f"{kind} invocation passed", flush=True)
    with tempfile.TemporaryDirectory() as temp:
        exercise(Path(temp), "Inference", typed=True)
    print("Typed Inference recovery, cancellation and uncertain child passed", flush=True)
    with tempfile.TemporaryDirectory() as temp:
        exercise(Path(temp), "Call workflow", crash=True)
    print("Process death after committed delivery recovered as uncertain", flush=True)
    with tempfile.TemporaryDirectory() as temp:
        agent_failures(Path(temp))
    print("Operational failure delivered to agent, invalid output stopped synthesis", flush=True)
    with tempfile.TemporaryDirectory() as temp:
        parallel_and_faults(Path(temp))
    print("Parallel invocation, scoped denial and crash-boundary checks passed")
