"""Native background scheduling, safe completion and interrupted job recovery."""
import copy
import json
import os
import sqlite3
import tempfile
import time
from pathlib import Path
from workflow_authoring import ROOT
from workflow_invocation import host as base_host, publish, finish, row, route
from workflow_scheduling import parallel, pending, answer

BINARY = Path(os.environ.get("XIN_QUALIFICATION_BINARY", ROOT / "tests/qualification/ModuleAuthoring/bin/Debug/net11.0/ModuleAuthoring"))


def host(*args, **kwargs):
    if os.environ.get("XIN_QUALIFICATION_LOGS") == "exclude":
        kwargs["args"] = (*kwargs.get("args", ()), "--persistence-probe", "--logs-exclude")
    return base_host(*args, **kwargs)


def operation_graph(kind="Qualification.CooperativeDelay"):
    graph=parallel();graph["id"]="background-operation"
    graph["rows"][2]=dict(id="left",title="Running operation",kind=kind,text="",value=dict(kind="literal",value=60000),
        cancellationSources=["cancel"],routes=[route("Done","Done","join")])
    graph["rows"][3]["routes"][0]["to"]="cancel"
    graph["rows"].append(row("cancel","Cancel","",[route("done","Done","join")]))
    graph["rows"][-2]["value"]=dict(kind="literal",value={"left":"unused","right":"unused"})
    return graph


def running_race(api, cooperative):
    d=dict(id="running-race-"+str(cooperative).lower(),title="Running operation race",start="entry",scheduling="explicit",data=dict(version=2,variables=[]),
        callable=dict(description="Race genuinely concurrent operations",input=dict(type="schema",contract={"type":"null"}),grants=[],outcomes=[dict(id="done",label="Done",schema={"type":"integer"})]),
        rows=[row("entry","Workflow Input","",[route("done","Continue","fork")]),row("fork","Parallel","",[route("first","First","first"),route("second","Second","second")]),
            *[dict(id=key,title=key,kind="Qualification.CooperativeDelay" if key=="first" or cooperative else "Qualification.SettlingDelay",text="",
                value=dict(kind="literal",value=500 if key=="first" else 60000 if cooperative else 1300),cancellationSources=["race"],routes=[route("Done","Done","race")]) for key in ("first","second")],
            row("race","Race","",[]),row("op-settle","Wait for settlement","",[route("done","Done","op-return")]),
            row("op-return","Return","",[route("done","Done","$finish")])])
    ports=api("workflow/manage/contracts",design=d,activity="race")["declaredOutcomes"]
    for index,port in enumerate(ports):
        key=str(index)
        d["rows"][4]["routes"].append(route(port["id"],port["label"],"settle-"+key))
        d["rows"] += [row("settle-"+key,"Wait for settlement","",[route("done","Done","return-"+key)]),
            dict(id="return-"+key,title="Return",kind="Return",text="",outcome="done",value=dict(kind="reference",source="ports.race."+port["id"]),routes=[route("done","Done","$finish")])]
    d["rows"][4]["routes"].append(route("operational","Propagate","op-settle"))
    publish(api,d)
    rid=api("run/submit",workflow=d["id"],input={"value":None},idempotencyKey=d["id"])["runId"]
    assert finish(api,rid)["result"]==500
    trace=api("execution/trace",runId=rid)
    signal=next(i for i,e in enumerate(trace) if e["type"]=="cancellation.requested")
    for key in ("first","second"):
        # Native scheduling plus actual background dispatch occurred before winner selection.
        starts=[i for i,e in enumerate(trace) if e["type"]=="activity.started" and e.get("activityId")==key+"__operation"]
        assert len([i for i in starts if i<signal])>=2,(key,trace)
    cancelled=[e for e in trace if e["type"]=="operation.produced_cancelled" and e.get("activityId")=="second"]
    assert bool(cancelled)==cooperative,trace
    assert sum(e["type"]=="cancellation.requested" for e in trace)==1


def exercise(state):
    with host(state,False,binary=BINARY) as api:
        graph=operation_graph("Qualification.UnexpectedFault")
        publish(api,graph)
        rid=api("run/submit",workflow=graph["id"],input={"value":True},idempotencyKey="fault")["runId"]
        assert finish(api,rid,"failed")["state"]=="failed"
        assert not any(e["type"]=="operation.produced_failure" for e in api("execution/trace",runId=rid))
        graph=operation_graph("Qualification.SettlingDelay");graph["id"]="interrupted-operation"
        publish(api,graph)
        rid=api("run/submit",workflow=graph["id"],input={"value":True},idempotencyKey="interrupt")["runId"]
        question=pending(api,rid,1)[0]
        for _ in range(200):
            starts=[e for e in api("execution/trace",runId=rid) if e["type"]=="activity.started" and e.get("activityId")=="left__operation"]
            if len(starts)>=2:break
            time.sleep(.02)
        else:raise AssertionError("Native background operation did not start")
        answer(api,question)
        for _ in range(100):
            if any(e["type"]=="cancellation.requested" for e in api("execution/trace",runId=rid)) and api("run/get",runId=rid)["state"]=="suspended":break
            time.sleep(.02)
        else:raise AssertionError("Cancellation request was not recorded")
        assert api("run/get",runId=rid)["state"]=="suspended"
        with sqlite3.connect(state/"elsa.db") as db:
            snapshot=json.loads(db.execute("SELECT WorkflowState FROM WorkflowInstances WHERE Id=?",(rid,)).fetchone()[0])
        assert json.loads(snapshot["properties"]["Xin:CancellationSignals"])==["cancel"]
        before=len(api("execution/trace",runId=rid))
    with host(state,False,binary=BINARY) as api:
        # No receipt proves settlement. A lost local job must never be replayed or labelled Cancelled.
        assert finish(api,rid,"interrupted")["state"]=="interrupted"
        assert not any(e["type"].startswith("operation.produced_") for e in api("execution/trace",runId=rid)[before:])
    with host(state,False,binary=BINARY) as api:
        running_race(api,True)
        running_race(api,False)
    for cancelled in (False, True):
        with host(state,False,binary=BINARY,args=("--crash-background-receipt",),crashed=True) as api:
            graph=operation_graph("Qualification.CooperativeDelay" if cancelled else "Qualification.SettlingDelay")
            graph["id"]="queued-cancelled" if cancelled else "queued-success"
            if not cancelled:graph["rows"][2]["value"]["value"]=1000
            publish(api,graph)
            rid=api("run/submit",workflow=graph["id"],input={"value":True},idempotencyKey=graph["id"])["runId"]
            question=pending(api,rid,1)[0]
            if cancelled:answer(api,question)
            for _ in range(200):
                with sqlite3.connect(state/"elsa.db") as db:
                    stored=db.execute("SELECT count(*) FROM BookmarkQueueItems WHERE WorkflowInstanceId=?",(rid,)).fetchone()[0]
                if stored:break
                time.sleep(.03)
            else:raise AssertionError("No native completion receipt persisted")
        with host(state,False,binary=BINARY,args=() if cancelled else ("--pause-background-completion",)) as api:
            if not cancelled:
                for _ in range(200):
                    if (state/"background-ready").exists():break
                    time.sleep(.02)
                else:raise AssertionError("Native completion did not reach the pre-commit barrier")
                answer(api,pending(api,rid,1)[0])
                # A distinct resume must not read/overwrite this still-uncommitted state.
                time.sleep(.2)
                (state/"background-release").touch()
            final=finish(api,rid,"cancelled" if cancelled else "completed")
            if not cancelled:
                assert final["result"]=={"left":"unused","right":"unused"},final
                trace=api("execution/trace",runId=rid)
                assert sum(e["type"]=="block.routed" and e.get("activityId")=="right" for e in trace)==1,trace
                assert sum(e["type"]=="cancellation.requested" for e in trace)==1,trace
            starts=[e for e in api("execution/trace",runId=rid) if e["type"]=="activity.started" and e.get("activityId")=="left"]
            assert len(starts)==1,starts
    print("Background native faults and interrupted cancellation recovery passed")


if __name__=="__main__":
    with tempfile.TemporaryDirectory() as state:exercise(Path(state))
