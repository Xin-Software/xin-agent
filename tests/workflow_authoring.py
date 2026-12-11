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


def route(key, label, to):
    return dict(id=key, label=label, to=to)


def row(key, kind, text, routes):
    return dict(id=key, title=key.title(), kind=kind, text=text, routes=routes)


def exercise(state):
    # Execution/loop/outcome scenarios live in their dedicated real-host suites.
    # This suite owns publication integrity, authorisation and session/type pinning.
    from workflow_invocation import host, publish, finish, waiting, typed_graph, ref, ret
    import copy

    def submit(api, workflow, key, value=None, session=None):
        args=dict(input={"value":value},idempotencyKey=key)
        args.update(sessionId=session) if session else args.update(workflow=workflow)
        return api("run/submit",**args)["runId"]

    def answer(api, question, value, key):
        api("interaction/respond",interactionId=question["interactionId"],expectedRevision=1,response=value,idempotencyKey=key)

    counter=typed_graph("session-counter",[
        dict(row("count","Set variable","",[route("done","Done","decide")]),variable="counter",variableScope="session",op="add",value=dict(kind="literal",value=1)),
        dict(row("decide","Choice","Count {{vars.session.counter}}",[
            dict(route("keep","Keep","ret"),output=dict(schema={"type":"null"},value=None)),
            dict(route("fail","Fail","bad"),output=dict(schema={"type":"null"},value=None)),
            route("operational","Propagate","operation-return")])),
        dict(row("bad","Convert","",[route("done","Done","bad-return")]),responseSchema={"type":"integer"},value={"kind":"convert","to":"integer","from":{"kind":"literal","value":"invalid"}}),
        ret("bad-return","ports.bad.done"),ret("ret","vars.session.counter"),ret("operation-return")],{"type":"integer"})
    counter["callable"]["input"]["contract"]={"type":"null"}
    counter["data"]["variables"]=[dict(name="counter",scope="session",schema={"type":"integer"},initialValue=0)]

    with host(state,True) as api:
        assert api("workflow/list")==[]
        runner_ws=websocket.create_connection(api.base.replace("http:","ws:")+"/v1/ws",suppress_origin=True,header=["Authorization: Bearer "+api.runner_token])
        try:
            request(runner_ws,"initialize",{})
            try:request(runner_ws,"workflow/manage/list",{})
            except ValueError as error:assert "operator_required" in str(error)
            else:raise AssertionError("Runner accessed workflow administration")
        finally:runner_ws.close()
        saved=api("workflow/manage/save",id=counter["id"],revision=0,design=counter,dataVersion=2)
        try:api("workflow/manage/save",id=counter["id"],revision=0,design=counter,dataVersion=2)
        except ValueError as error:assert "changed" in str(error)
        else:raise AssertionError("Stale draft overwrote newer save")
        assert not api("workflow/manage/check",id=counter["id"],revision=saved["revision"])["errors"]
        published=api("workflow/manage/publish",id=counter["id"],revision=saved["revision"])
        session=api("session/start",workflow=counter["id"])
        first=submit(api,counter["id"],"first",session=session["sessionId"])
        question=waiting(api,first)
        assert question["description"]=="Count 1",question
        # Numeric-looking text remains a string and cannot be assigned to the integer.
        wrong=copy.deepcopy(counter);wrong["id"]="invalid-assignment";wrong["rows"][1]["value"]["value"]="1"
        draft=api("workflow/manage/save",id=wrong["id"],revision=0,design=wrong,dataVersion=2)
        assert api("workflow/manage/check",id=wrong["id"],revision=draft["revision"])["errors"]
        try:api("workflow/manage/publish",id=wrong["id"],revision=draft["revision"])
        except ValueError:pass
        else:raise AssertionError("Server published incompatible assignment")
        # A historical graph is rejected, rather than inferred or migrated.
        old=dict(id="obsolete",title="Obsolete",start="text",rows=[row("text","Text input","Text",[route("done","Done","$finish")])])
        draft=api("workflow/manage/save",id="obsolete",revision=0,design=old)
        assert any("Recreate obsolete" in e for e in api("workflow/manage/check",id="obsolete",revision=draft["revision"])["errors"])
    with host(state,True) as api:
        restored=waiting(api,first)
        assert restored["interactionId"]==question["interactionId"] and restored["description"]==question["description"]
        answer(api,restored,"keep","first-answer")
        assert finish(api,first)["result"]==1
        assert submit(api,counter["id"],"first",session=session["sessionId"])==first
        for key,number,action in [("failed",2,"fail"),("cancelled",2,"cancel"),("next",2,"keep")]:
            run=submit(api,counter["id"],key,session=session["sessionId"])
            q=waiting(api,run);assert q["description"]==f"Count {number}",q
            if action=="cancel":api("run/cancel",runId=run)
            else:answer(api,q,action,key+"-answer")
            final=finish(api,run,{"fail":"failed","cancel":"cancelled","keep":"completed"}[action])
            if action=="keep":assert final["result"]==number
        other=api("session/start",workflow=counter["id"])["sessionId"]
        run=submit(api,counter["id"],"other",session=other)
        q=waiting(api,run);assert q["description"]=="Count 1";answer(api,q,"keep","other-answer");assert finish(api,run)["result"]==1
        # Pinned session declarations do not adopt later drafts/revisions.
        updated=copy.deepcopy(counter);updated["title"]="Changed counter"
        next_version=publish(api,updated,published["revision"])
        run=submit(api,counter["id"],"pinned",session=session["sessionId"])
        assert api("run/get",runId=run)["workflowVersion"]==session["workflowVersion"]
        q=waiting(api,run);assert q["description"]=="Count 3";answer(api,q,"keep","pinned-answer");finish(api,run)
        definition=dict(id="ReviewResult",description="Review result",schema={"type":"object","properties":{"accepted":{"type":"boolean"},"summary":{"type":"string"}},"required":["accepted","summary"],"additionalProperties":False})
        assert api("type/register",**definition)["revision"]==1
        typed=typed_graph("typed-session-review",[
            dict(row("count","Set variable","",[route("done","Done","question")]),variable="visits",variableScope="session",op="add",value=dict(kind="literal",value=1)),
            dict(row("question","Text input","Review visit {{vars.session.visits}}",[route("done","Done","ret")]),responseSchema={"$ref":"global:ReviewResult"}),
            ret("ret","vars.session.visits")],{"type":"integer"})
        typed["callable"]["input"]["contract"]={"type":"null"}
        typed["data"]["variables"]=[dict(name="visits",scope="session",schema={"type":"integer"},initialValue=0)]
        publish(api,typed)
        review_session=api("session/start",workflow=typed["id"])["sessionId"]
        review=submit(api,typed["id"],"review1",session=review_session)
        review_question=waiting(api,review)
        assert review_question["responseSchema"]==definition["schema"]
        assert api("type/register",id="ReviewResult",description="Changed",schema={"type":"boolean"})["revision"]==2
    with host(state,True) as api:
        payload={"accepted":False,"summary":"Needs changes"}
        q=waiting(api,review);assert q["interactionId"]==review_question["interactionId"]
        try:answer(api,q,True,"invalid-response")
        except ValueError:pass
        else:raise AssertionError("Recovered question adopted mutable global type")
        answer(api,q,payload,"review-answer")
        assert finish(api,review)["result"]==1
        second=submit(api,"typed-session-review","review2",session=review_session)
        q=waiting(api,second);assert q["responseSchema"]==definition["schema"]
        answer(api,q,payload,"review-answer2");assert finish(api,second)["result"]==2
        # Invalid external edits retain the last qualified immutable revision.
        path=state/"workflows"/(counter["id"]+".json");body=path.read_text()
        path.write_text("{")
        current=api("workflow/manage/get",id=counter["id"])
        assert current["published"]==next_version["basis"]
        try:api("workflow/manage/publish",id=counter["id"],revision=next_version["revision"],published=next_version["basis"])
        except ValueError:pass
        else:raise AssertionError("Publication replaced invalid externally edited file")
        path.write_text(body)
        api("workflow/manage/unpublish",id=counter["id"],revision=next_version["revision"],published=next_version["basis"])
        assert not any(w["name"]==counter["id"] for w in api("workflow/list"))
        assert api("workflow/manage/get",id=counter["id"])["draft"]
        run=submit(api,counter["id"],"after-unpublish",session=session["sessionId"])
        assert api("run/get",runId=run)["workflowVersion"]==session["workflowVersion"]
        q=waiting(api,run);answer(api,q,"keep","last-answer");assert finish(api,run)["result"]==4


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as directory:exercise(Path(directory))
    print("Typed authoring, draft integrity, session lifecycle and pinned named-type recovery passed")
