from record_queries import records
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
def host(state, ai, *, binary=None, args=(), crashed=False, configuration=None):
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        port = listener.getsockname()[1]
    token = secrets.token_hex(32)
    app = "Xin.Agent.AI" if ai else "Xin.Agent.Service"
    binary = binary or ROOT / f"src/{app}/bin/Debug/net11.0/{app}"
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
    env.update(configuration or {})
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
            api = lambda method, **params: request(ws, method, params)
            api.base = f"http://127.0.0.1:{port}"
            api.runner_token = env["XIN_RUNNER_TOKEN"]
            api.operator_token = token
            api.pid = proc.pid
            yield api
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
        ), (current, records(api,rid))
        time.sleep(0.05)
    raise AssertionError(
        (
            "missing prompt",
            api("run/get", runId=rid),
            records(api,rid,"children"),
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
                records(api,rid),
            )
            return current
        time.sleep(0.05)
    raise AssertionError(("timeout", current))


def ref(source):
    return dict(kind="reference",source=source)


def ret(key, source=None, outcome="done"):
    return dict(row(key,"Return","",[route("done","Done","$finish")]),
        **({"outcome":outcome,"value":ref(source)} if source else {}))


def typed_graph(key, rows, schema=None, grants=None):
    return dict(id=key,title=key,start="entry",scheduling="explicit",data=dict(version=2,variables=[]),
        callable=dict(description=key,input=dict(type="schema",contract={"type":"string"}),
            outcomes=[dict(id="done",label="Done",schema=schema or {"type":"string"})],grants=grants or []),
        rows=[row("entry","Workflow Input","",[route("done","Continue",rows[0]["id"])])]+rows)


def text(key, target):
    return dict(row(key,"Text input","",[route("done","Done",target)]),value=ref("ports.entry.done"))


def caller(api,key,kind,binding,destination=None):
    call=dict(row(key,kind,"",[]),tools=[binding],value=ref("ports.entry.done"),model="default")
    if kind=="Intelligent Dispatch":call["toolAssignmentIds"]={binding:key+"-assignment"}
    probe=typed_graph("projection",[call])
    ports=[dict(id="done",label="Done")] if kind=="Managed Agent" else api("workflow/manage/contracts",design=probe,activity=key)["declaredOutcomes"]
    returns=[]
    for port in ports:
        target=destination or "ret-"+port["id"][:16]
        call["routes"].append(route(port["id"],port["label"],target))
        if not destination:returns.append(ret(target,"ports."+key+"."+port["id"]))
    if kind in ("Call workflow","Intelligent Dispatch"):
        call["routes"].append(route("operational","Propagate",destination or key+"-operational"))
        if not destination:returns.append(ret(key+"-operational"))
    return call,returns


def exercise(directory, kind, *, crash=False, typed=False):
    ai = kind != "Call workflow"
    with host(directory, ai) as api:
        graph=typed_graph("review",[text("reviewer","ret"),ret("ret","ports.reviewer.done")])
        saved=publish(api,graph)
        binding="workflow:review@"+saved["basis"]
        assert binding in api("workflow/manage/list")["tools"]
        call,returns=caller(api,"invoke",kind,binding)
        parent=typed_graph("parent",[call,*returns])
        publish(api,parent)
        rid = api(
            "run/submit",
            workflow="parent",
            input={"value": "Question"},
            idempotencyKey="first",
        )["runId"]
        prompt = waiting(api, rid)
        (child,) = records(api,rid,"children")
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
            interrupted = api("run/submit", workflow="parent", input={"value":"Interrupted"},
                              idempotencyKey="interrupted-child")["runId"]
            interrupted_child = waiting(api, interrupted)["runId"]

    if typed:
        # Inject a settled interrupted receipt at the durable delivery boundary with the host offline.
        with sqlite3.connect(directory / "xin.db") as db:
            db.execute("UPDATE runs SET state='interrupted' WHERE id=?", (interrupted_child,))
            db.execute("UPDATE block_questions SET state='invalidated' WHERE run=?", (interrupted_child,))
            db.execute("UPDATE runs SET state='resuming' WHERE id=?", (interrupted,))
    if crash:
        probe = ROOT / "tests/qualification/ModuleAuthoring/bin/Debug/net11.0/ModuleAuthoring"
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
            assert api("run/submit", workflow="parent", input={"value": "Question"}, idempotencyKey="first")["runId"] == rid
            (receipt,) = records(api,rid,"children")
            assert receipt["state"] == "completed" and json.loads(receipt["output"]) == "Approved"
            with sqlite3.connect(directory / "xin.db") as db:
                assert db.execute("SELECT consumed FROM invocations WHERE parent=?", (rid,)).fetchall() == [(1,)]
                assert db.execute("PRAGMA foreign_key_check").fetchall() == []
        return
    with host(directory, ai) as api:
        if typed:
            assert finish(api, interrupted, "uncertain").get("result") is None
            edge, = records(api,interrupted,"children")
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
        assert (json.loads(completed["result"])["value"] if kind=="Managed Agent" else completed["result"]) == "Approved", completed
        assert (
            api("usage/get", runId=rid)["calls"]
            == {"Call workflow": 0, "Intelligent Dispatch": 1, "Managed Agent": 2}[kind]
        )
        (child,) = records(api,rid,"children")
        assert api("execution/detail", executionId=child["child"])["parentExecutionId"] == rid
        assert json.loads(child["output"]) == "Approved" and child["state"] == "completed"
        with sqlite3.connect(directory / "elsa.db") as db:
            assert db.execute("SELECT Id FROM WorkflowInstances WHERE ParentWorkflowInstanceId=?", (rid,)).fetchall() == [(child["child"],)]
        other = api(
            "run/submit",
            workflow="parent",
            input={"value": "Question"},
            idempotencyKey="cancel",
        )["runId"]
        waiting(api, other)
        api("run/cancel", runId=other)
        finish(api, other, "cancelled")
        (descendant,) = records(api,other,"children")
        finish(api, descendant["child"], "cancelled")
        if kind == "Call workflow" or typed:
            revoked = api(
                "run/submit",
                workflow="parent",
                input={"value": "Question"},
                idempotencyKey="revoked",
            )["runId"]
            request = waiting(api, revoked)
            api("workflow/manage/unpublish",id=graph["id"],revision=updated["revision"],published=updated["basis"])
            assert not any(resource["type"]=="workflow" and resource["id"]=="review" for resource in api("resource/list"))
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
        conversion=dict(row("calculate","Convert","",[route("done","Done","ret")]),
            responseSchema={"type":"integer"},value={"kind":"convert","to":"integer","from":ref("ports.entry.done")})
        child=typed_graph("failed-child",[conversion,ret("ret","ports.calculate.done")],{"type":"integer"})
        version=publish(api,child)["basis"]
        binding="workflow:failed-child@"+version
        invalid=dict(child,id="bad-output",callable=dict(child["callable"],outcomes=[dict(id="done",label="Done",schema={"type":"boolean"})]))
        saved=api("workflow/manage/save",id=invalid["id"],revision=0,design=invalid,dataVersion=2)
        errors=api("workflow/manage/check",id=invalid["id"],revision=saved["revision"])["errors"]
        assert any("incompatible" in error for error in errors),errors
        for kind in ("Managed Agent","Intelligent Dispatch"):
            call,returns=caller(api,"invoke",kind,binding)
            graph=typed_graph("failure-"+kind.lower().replace(" ","-"),[call,*returns])
            if kind=="Intelligent Dispatch":
                # Direct response and child result have independent application contracts.
                graph["callable"]["outcomes"].append(dict(id="number",label="Number",schema={"type":"integer"}))
                for item in returns:
                    if item.get("value") and not item["value"]["source"].endswith(".response"):item["outcome"]="number"
            publish(api,graph)
            run=api("run/submit",workflow=graph["id"],input={"value":"invalid"},idempotencyKey=kind.replace(" ","-"))["runId"]
            result=finish(api,run,"completed" if kind=="Managed Agent" else "failed")
            receipt,=records(api,run,"children")
            assert receipt["state"]=="failed",receipt
            assert api("usage/get",runId=run)["calls"]==(2 if kind=="Managed Agent" else 1)
            if kind=="Managed Agent":assert "conversion_invalid" in result["result"],result


def parallel_and_faults(directory):
    with host(directory, False) as api:
        child=typed_graph("reader",[text("question","ret"),ret("ret","ports.question.done")])
        version=publish(api,child)["basis"]
        binding="workflow:reader@"+version
        left,_=caller(api,"left","Call workflow",binding,"merge-left")
        right,_=caller(api,"right","Call workflow",binding,"merge-right")
        lp=next(r["id"] for r in left["routes"] if r["id"]!="operational")
        rp=next(r["id"] for r in right["routes"] if r["id"]!="operational")
        graph=typed_graph("pair",[
            row("fork","Parallel","",[route("one","One","left"),route("two","Two","right")]),left,right,
            row("merge-left","Merge","",[route("done","Done","join")]),
            row("merge-right","Merge","",[route("done","Done","join")]),
            row("join","Join","",[route("done","Done","format")]),
            dict(row("format","Format text","",[route("done","Done","ret")]),value=dict(kind="template",value="{{ports.left."+lp+"}} / {{ports.right."+rp+"}}")),
            ret("ret","ports.format.done")],grants=["workflow/reader"])
        pair_version=publish(api,graph)["basis"]
        call,returns=caller(api,"pair","Call workflow","workflow:pair@"+pair_version)
        publish(api,typed_graph("nested",[call,*returns]))
        rid = api(
            "run/submit",
            workflow="nested",
            input={"value": "input"},
            idempotencyKey="parallel",
        )["runId"]
        for _ in range(200):
            prompts = [
                q for q in api("interaction/list", runId=rid) if q["state"] == "pending"
            ]
            if len(prompts) == 2:
                break
            time.sleep(0.05)
        assert len(prompts) == 2, records(api,rid,"children")
        (pair,) = records(api,rid,"children")
        branches = records(api,pair["child"],"children")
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
        # Ordinary Call Workflow can be followed by an independent parent interaction.
        call,returns=caller(api,"invoke","Call workflow",binding,"question")
        native=typed_graph("native-parent",[call,text("question","ret"),ret("ret","ports.question.done")])
        publish(api,native)
        native_run=api("run/submit",workflow="native-parent",input={"value":"first"},idempotencyKey="native")["runId"]
        for is_parent in [False,True]:
            question=waiting(api,native_run)
            assert (question["runId"]==native_run)==is_parent
            api("interaction/respond",interactionId=question["interactionId"],expectedRevision=1,response="answer",idempotencyKey=question["interactionId"])
        finish(api,native_run)
        # A denied branch cannot borrow invoke authority from a sibling.
        call,returns=caller(api,"left","Call workflow",binding)
        denied_graph=typed_graph("denied",[call,*returns])
        denied_graph["rows"][0]["routes"][0]["grants"]=[]
        publish(api,denied_graph)
        denied = api(
            "run/submit",
            workflow="denied",
            input={"value": "input"},
            idempotencyKey="denied",
        )["runId"]
        finish(api, denied, "failed")
        assert not records(api,denied,"children")
        # Independent SQLite failure after Elsa persists the wait and before admission is armed.
        with sqlite3.connect(directory / "xin.db") as db:
            db.execute(
                "CREATE TRIGGER stop_dispatch BEFORE UPDATE OF armed ON invocations WHEN NEW.armed=1 BEGIN SELECT RAISE(ABORT,'injected'); END;"
            )
        lost = api(
            "run/submit",
            workflow="pair",
            input={"value": "input"},
            idempotencyKey="rollback",
        )["runId"]
        finish(api, lost, "uncertain")
        children = records(api,lost,"children")
        assert len(children) == 2 and all(c["state"] == "cancelled" for c in children)
        with sqlite3.connect(directory / "xin.db") as db:
            db.execute("DROP TRIGGER stop_dispatch")
    with host(directory, False) as api:
        assert (
            api(
                "run/submit",
                workflow="pair",
                input={"value": "input"},
                idempotencyKey="rollback",
            )["runId"]
            == lost
        )
        assert len(records(api,lost,"children")) == 2


if __name__ == "__main__":
    for kind in ("Call workflow", "Intelligent Dispatch", "Managed Agent"):
        with tempfile.TemporaryDirectory() as temp:
            exercise(Path(temp), kind)
        print(f"{kind} invocation passed", flush=True)
    with tempfile.TemporaryDirectory() as temp:
        exercise(Path(temp), "Intelligent Dispatch", typed=True)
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
