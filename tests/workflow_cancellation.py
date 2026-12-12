from record_queries import records
# /// script
# dependencies = ["websocket-client==1.9.0"]
# ///
"""Explicit best-effort cancellation, independent Race ports and native settlement."""
import copy
import json
import sqlite3
import tempfile
from pathlib import Path
from workflow_invocation import host, publish, finish, row, route
from workflow_scheduling import pending


def graph(api):
    d=dict(id="cancel-race",title="Typed race",start="entry",scheduling="explicit",data=dict(version=2,variables=[]),
        callable=dict(description="Race two answers",input=dict(type="schema",contract={"type":"null"}),grants=[],outcomes=[dict(id="text",label="Text",schema={"type":"string"}),dict(id="count",label="Count",schema={"type":"integer"})]),
        rows=[row("entry","Workflow Input","",[route("done","Continue","fork")]),row("fork","Parallel","",[route("text","Text","text"),route("count","Count","count")]),
            dict(id="text",title="Text",kind="Text input",text="Enter text",cancellationSources=["race"],routes=[route("done","Done","race")]),
            dict(id="count",title="Count",kind="Text input",text="Enter count",responseSchema={"type":"integer"},cancellationSources=["race"],routes=[route("done","Done","race")]),
            row("race","Race","",[]),
            *[row("settle-"+k,"Wait for settlement","",[route("done","Settled","return-"+k)]) for k in ("text","count")],
            *[dict(id="return-"+k,title="Return",kind="Return",text="",outcome=k,routes=[route("done","Done","$finish")]) for k in ("text","count")]])
    ports=api("workflow/manage/contracts",design=d,activity="race")["declaredOutcomes"]
    for port in ports:
        key="text" if port["schema"]["type"]=="string" else "count"
        d["rows"][4]["routes"].append(route(port["id"],port["label"],"settle-"+key))
        next(r for r in d["rows"] if r["id"]=="return-"+key)["value"]=dict(kind="reference",source="ports.race."+port["id"])
    d["rows"][4]["routes"].append(route("operational","Failure or cancellation","op-settle"))
    d["rows"].append(row("op-settle","Wait for settlement","",[route("done","Settled","op-return")]))
    d["rows"].append(dict(id="op-return",title="Propagate",kind="Return",text="",routes=[route("done","Done","$finish")]))
    return d


def exercise(state):
    with host(state,True) as api:
        for mode in ("first-failure","first-success","all-failure","cancelled"):
            candidate=graph(api);candidate["id"]="race-"+mode
            for outcome in candidate["callable"]["outcomes"]:outcome["schema"]={"type":"integer"}
            for participant in candidate["rows"]:
                if participant["id"] not in ("text","count"):continue
                value="8" if mode=="first-success" and participant["id"]=="text" else "9" if mode=="first-failure" and participant["id"]=="count" else "invalid"
                participant.update(kind="Convert",text="",responseSchema={"type":"integer"},
                    value={"kind":"convert","to":"integer","from":{"kind":"literal","value":value}})
            if mode=="cancelled":
                candidate["rows"][1]["routes"][0]["to"]="cancel-first"
                candidate["rows"].append(row("cancel-first","Cancel","",[route("done","Done","text")]))
                candidate["rows"][2]["cancellationSources"]=["cancel-first"]
                candidate["rows"][3].update(kind="Text input",value={"kind":"literal","value":"Await losing participant"})
            publish(api,candidate)
            run=api("run/submit",workflow=candidate["id"],input={"value":None},idempotencyKey=candidate["id"])["runId"]
            completed=finish(api,run,"cancelled" if mode=="cancelled" else "completed" if mode=="first-success" else "failed")
            if mode=="first-success":assert completed["result"]==8 and completed["outcome"]=="text",completed
            trace=records(api,run)
            assert sum((e["provenance"] or {}).get("cancellationRequest") is not None for e in trace)==(2 if mode=="cancelled" else 1),trace
            with sqlite3.connect(state/"elsa.db") as db:
                snapshot=json.loads(db.execute("SELECT WorkflowState FROM WorkflowInstances WHERE Id=?",(run,)).fetchone()[0])
            winner=json.loads(snapshot["properties"]["Xin:Race:race"])
            assert winner["source"]=="text",winner
            assert not any(q["state"]=="pending" for q in api("interaction/list",runId=run))
    for key,value in (("text","[1,2]"),("count",42)):
        with host(state,True) as api:
            d=graph(api)
            if key=="text":publish(api,d)
            run=api("run/submit",workflow=d["id"],input={"value":None},idempotencyKey=key)["runId"]
            questions=pending(api,run,2)
        with host(state,True) as api:
            restored=pending(api,run,2)
            assert {q["interactionId"] for q in questions}=={q["interactionId"] for q in restored}
            q=next(q for q in restored if q["title"].lower()==key)
            api("interaction/respond",interactionId=q["interactionId"],expectedRevision=1,idempotencyKey=key,response=value)
            result=finish(api,run)
            assert result["result"]==value and result["outcome"]==key,result
            states={q["title"].lower():q["state"] for q in api("interaction/list",runId=run)}
            assert states[key]=="resolved" and states["count" if key=="text" else "text"]=="cancelled",states
            trace=records(api,run)
            assert sum((e["provenance"] or {}).get("cancellationRequest") is not None for e in trace)==1,trace
            loser=next(x for x in restored if x["interactionId"]!=q["interactionId"])
            try:api("interaction/respond",interactionId=loser["interactionId"],expectedRevision=1,idempotencyKey="late",response=1 if key=="text" else "late")
            except ValueError:pass
            else:raise AssertionError("Cancelled interaction accepted a response")
            bad=copy.deepcopy(d);bad["id"]="unsafe-"+key
            for r in bad["rows"][4]["routes"]:r["to"]=r["to"].replace("settle-","return-")
            bad["rows"]=[r for r in bad["rows"] if not r["id"].startswith("settle-")]
            saved=api("workflow/manage/save",id=bad["id"],revision=0,design=bad)
            errors=api("workflow/manage/check",id=bad["id"],revision=saved["revision"])["errors"]
            assert any("Wait for settlement" in error for error in errors),errors

    # Cancel an explicitly subscribed callable while its child owns a human bookmark.
    with host(state,True) as api:
        child=dict(id="cancel-child",title="Child question",start="entry",scheduling="explicit",data=dict(version=2,variables=[]),
            callable=dict(description="Suspended child",input=dict(type="schema",contract={"type":"null"}),grants=[],outcomes=[dict(id="done",label="Done",schema={"type":"string"})]),
            rows=[row("entry","Workflow Input","",[route("done","Continue","ask")]),row("ask","Text input","Child operation",[route("done","Continue","ret")]),
                dict(id="ret",title="Return",kind="Return",text="",outcome="done",value=dict(kind="reference",source="ports.ask.done"),routes=[route("done","Done","$finish")])])
        revision=publish(api,child)
        d=graph(api);d["id"]="cancel-callable";d["callable"]["grants"]=["workflow/cancel-child"]
        call=next(r for r in d["rows"] if r["id"]=="text")
        call.update(kind="Call workflow",text="",tools=["workflow:cancel-child@"+revision["basis"]],value=dict(kind="literal",value=None),routes=[])
        port,=api("workflow/manage/contracts",design=d,activity="text")["declaredOutcomes"]
        call["routes"]=[route(port["id"],port["label"],"race")]
        publish(api,d)
        run=api("run/submit",workflow=d["id"],input={"value":None},idempotencyKey="child-cancel")["runId"]
        questions=pending(api,run,2)
    with host(state,True) as api:
        questions=pending(api,run,2)
        q=next(q for q in questions if q["title"]=="Count")
        api("interaction/respond",interactionId=q["interactionId"],expectedRevision=1,idempotencyKey="cancel-child",response=7)
        result=finish(api,run)
        assert result["result"]==7 and result["outcome"]=="count",result
        children=records(api,run,"children")
        assert len(children)==1 and children[0]["state"]=="cancelled",children
        assert all(q["state"]!="pending" for q in api("interaction/list",runId=run))

    # Cancelling a Loop owns its native iteration subtree, but waits for its child invocation.
    from workflow_loops import body
    from workflow_scheduling import parallel, answer
    with host(state,True) as api:
        iteration=body();iteration["id"]="cancel-iteration"
        revision=publish(api,iteration)
        joined=parallel();joined["id"]="cancel-loop-join"
        joined["rows"][2]=dict(id="left",title="Loop",kind="Loop",text="",tools=["workflow:cancel-iteration@"+revision["basis"]],
            repeatOutcome="repeat",value=dict(kind="literal",value=0),cancellationSources=["cancel"],routes=[])
        port,=api("workflow/manage/contracts",design=joined,activity="left")["declaredOutcomes"]
        joined["rows"][2]["routes"]=[route(port["id"],port["label"],"join")]
        joined["rows"][3]["routes"][0]["to"]="cancel"
        joined["rows"][-1]["value"]=dict(kind="literal",value={"left":"unused","right":"unused"})
        joined["rows"].append(row("cancel","Cancel","",[route("done","Done","join")]))
        publish(api,joined)
        loop_run=api("run/submit",workflow=joined["id"],input={"value":True},idempotencyKey="loop-cancel")["runId"]
        pending(api,loop_run,2)
    with host(state,True) as api:
        question=next(q for q in pending(api,loop_run,2) if q["title"]=="Right")
        answer(api,question)
        assert finish(api,loop_run,"cancelled")["state"]=="cancelled"
        children=records(api,loop_run,"children")
        assert len(children)==1 and children[0]["state"]=="cancelled",children

    with host(state,True) as api:
        d=dict(id="latched-cancel",title="Latched cancellation",start="entry",scheduling="explicit",data=dict(version=2,variables=[]),
            callable=dict(description="Best effort",input=dict(type="schema",contract={"type":"null"}),grants=[],outcomes=[dict(id="done",label="Done",schema={"type":"null"})]),
            rows=[row("entry","Workflow Input","",[route("done","Continue","fork")]),row("fork","Parallel","",[route("first","First","cancel"),route("second","Second","unrelated")]),
                row("cancel","Cancel","",[route("done","Continue","hold")]),row("hold","Text input","Hold before the subscriber activates",[route("done","Continue","late")]),
                dict(id="late",title="Must not ask",kind="Text input",text="Do not display",cancellationSources=["cancel"],routes=[route("done","Continue","settle")]),
                row("unrelated","Text input","Unrelated work",[route("done","Continue","settle")]),row("settle","Wait for settlement","",[route("done","Settled","ret")]),
                dict(id="ret",title="Return",kind="Return",text="",outcome="done",value=dict(kind="literal",value=None),routes=[route("done","Done","$finish")])])
        publish(api,d)
        run=api("run/submit",workflow=d["id"],input={"value":None},idempotencyKey="latch")["runId"]
        questions=pending(api,run,2)
        assert not any(q["title"]=="Must not ask" for q in questions)
        with sqlite3.connect(state/"elsa.db") as db:
            snapshot=json.loads(db.execute("SELECT WorkflowState FROM WorkflowInstances WHERE Id=?",(run,)).fetchone()[0])
            assert json.loads(snapshot["properties"]["Xin:CancellationSignals"])==["cancel"]
    with host(state,True) as api:
        questions=pending(api,run,2)
        hold=next(q for q in questions if q["title"]=="Hold")
        api("interaction/respond",interactionId=hold["interactionId"],expectedRevision=1,idempotencyKey="hold",response="continue")
        remaining=pending(api,run,1)
        assert remaining[0]["title"]=="Unrelated"
        assert not any(q["title"]=="Must not ask" for q in api("interaction/list",runId=run))
        q=remaining[0]
        api("interaction/respond",interactionId=q["interactionId"],expectedRevision=1,idempotencyKey="unrelated",response="continue")
        assert finish(api,run,"cancelled")["result"] is None


if __name__=="__main__":
    with tempfile.TemporaryDirectory() as directory:exercise(Path(directory))
    print("Best-effort cancellation and typed Race qualification passed")
