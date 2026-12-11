"""Functional propagation on the real Elsa host, with native checkpoint recovery."""
import copy
import json
import sqlite3
import tempfile
from pathlib import Path
from workflow_invocation import host, publish, finish, row, route
from workflow_authoring import ROOT
from workflow_scheduling import ref, pending, answer, parallel


def graph():
    return dict(id="operational-sequence",title="Operational sequence",start="entry",scheduling="explicit",
        data=dict(version=2,variables=[]),callable=dict(description="Convert and propagate",input=dict(type="schema",contract={"type":"string"}),
        outcomes=[dict(id="done",label="Done",schema={"type":"integer"})],grants=[]),rows=[
            row("entry","Workflow Input","",[route("done","Done","convert")]),
            dict(id="convert",title="Convert",kind="Convert",text="",responseSchema={"type":"integer"},value=dict(kind="convert",to="integer",from_=ref("ports.entry.done")),routes=[route("done","Done","after")]),
            dict(id="after",title="Bypassed question",kind="Text input",text="Must not ask after failure",responseSchema={"type":"integer"},routes=[route("done","Done","ret")]),
            dict(id="ret",title="Return",kind="Return",text="",outcome="done",value=ref("ports.after.done"),routes=[route("done","Done","$finish")])])


def exercise(state):
    design=graph()
    design["rows"][1]["value"]["from"]=design["rows"][1]["value"].pop("from_")
    with host(state,True) as api:
        publish(api,design)
        rid=api("run/submit",workflow=design["id"],input={"value":"invalid"},idempotencyKey="failure")["runId"]
        result=finish(api,rid,"failed")
        assert result["state"]=="failed",result
        assert not api("interaction/list",runId=rid)
        with sqlite3.connect(state/"xin.db") as db:
            terminal=json.loads(db.execute("SELECT value FROM block_values WHERE run=? AND name='reply.operation'",(rid,)).fetchone()[0])
        assert terminal["case"]=="failure" and terminal["payload"]["evidence"]["runId"]==rid,terminal
        trace=api("execution/trace",runId=rid)
        assert sum(e["type"]=="operation.produced_failure" for e in trace)==1,trace
        assert sum(e["type"]=="operation.propagated_failure" for e in trace)==2,trace
        recovered=copy.deepcopy(design)
        recovered["id"]="operational-recovery"
        recovered["rows"][2]=dict(id="after",title="Recover",kind="Convert",text="",responseSchema={"type":"integer"},
            value=dict(kind="convert",to="integer",**{"from":dict(kind="literal",value="7")}),
            recoveryInput=dict(kind="literal",value=7),routes=[route("done","Done","ret")])
        publish(api,recovered)
        run=api("run/submit",workflow=recovered["id"],input={"value":"invalid"},idempotencyKey="recover")["runId"]
        result=finish(api,run)
        assert result["state"]=="completed" and result["result"]==7,result
        # Persist an operational value while an independent branch remains suspended.
        joined=parallel()
        joined["id"]="operational-join"
        joined["rows"][2]=dict(design["rows"][1],id="left",title="Failure",value=dict(kind="convert",to="integer",**{"from":dict(kind="literal",value="invalid")}),routes=[route("done","Done","join")])
        joined["rows"][-1]["value"]=dict(kind="literal",value={"left":"unused","right":"unused"})
        publish(api,joined)
        joined_run=api("run/submit",workflow=joined["id"],input={"value":True},idempotencyKey="join")["runId"]
        question=pending(api,joined_run,1)[0]
    with host(state,True) as api:
        restored=pending(api,joined_run,1)[0]
        assert restored["interactionId"]==question["interactionId"]
        answer(api,restored)
        assert finish(api,joined_run,"failed")["state"]=="failed"
        trace=api("execution/trace",runId=joined_run)
        assert sum(e["type"]=="operation.produced_failure" for e in trace)==1
        assert sum(e["type"]=="operation.propagated_failure" for e in trace)==2
    with host(state,True) as api:
        cancelled=parallel();cancelled["id"]="cooperative-cancel-join"
        cancelled["rows"][2]["cancellationSources"]=["cancel"]
        cancelled["rows"][3]["routes"][0]["to"]="cancel"
        cancelled["rows"].append(row("cancel","Cancel","",[route("done","Done","join")]))
        publish(api,cancelled)
        cancelled_run=api("run/submit",workflow=cancelled["id"],input={"value":True},idempotencyKey="cancel-join")["runId"]
        questions=pending(api,cancelled_run,2)
    with host(state,True) as api:
        questions=pending(api,cancelled_run,2)
        signal=next(q for q in questions if q["title"]=="Right")
        stale=next(q for q in questions if q["title"]=="Left")
        answer(api,signal)
        assert finish(api,cancelled_run,"cancelled")["result"] is None
        try: answer(api,stale)
        except (RuntimeError, ValueError): pass
        else: raise AssertionError("A cancelled question accepted a stale response")
        trace=api("execution/trace",runId=cancelled_run)
        assert sum(e["type"]=="operation.cancellation_settled" for e in trace)==1
        assert sum(e["type"]=="operation.propagated_cancelled" for e in trace)==2
    with host(state,True) as api:
        child=copy.deepcopy(design);child["id"]="operational-child"
        revision=publish(api,child)
        binding="workflow:"+child["id"]+"@"+revision["basis"]
        for kind in ("Call workflow","Inference","Agent"):
            parent=copy.deepcopy(design);parent["id"]="operational-parent-"+kind.lower().replace(" ","-")
            parent["callable"]["outcomes"][0]["schema"]={"type":"string"} if kind=="Agent" else {"type":"integer"}
            call=dict(id="invoke",title="Invoke child",kind=kind,text="",value=dict(kind="literal",value="invalid"),tools=[binding],routes=[])
            if kind=="Inference":call["toolAssignmentIds"]={binding:"child"}
            parent["rows"]=[row("entry","Workflow Input","",[route("done","Done","invoke")]),call]
            ports=api("workflow/manage/contracts",design=parent,activity="invoke")["declaredOutcomes"] if kind!="Agent" else [dict(id="done",label="Done",schema={"type":"string"})]
            for port in ports:
                outcome="response" if kind=="Inference" and port["id"]=="response" else "done"
                if outcome=="response":parent["callable"]["outcomes"].append(dict(id="response",label="Response",schema={"type":"string"}))
                call["routes"].append(route(port["id"],port["label"],"ret-"+outcome))
                parent["rows"].append(dict(id="ret-"+outcome,title="Return",kind="Return",text="",outcome=outcome,value=ref("ports.invoke."+port["id"]),routes=[route("done","Done","$finish")]))
            if kind=="Inference":
                call["routes"].append(route("operational","Operational continuation","op-return"))
                parent["rows"].append(dict(id="op-return",title="Propagate",kind="Return",text="",routes=[route("done","Done","$finish")]))
            if kind in ("Inference","Agent"):
                call["cancellationSources"]=["cancel-parent"]
                destination=call["routes"][0]["to"]
                call["routes"][0]["to"]="cancel-parent"
                parent["rows"].append(row("cancel-parent","Cancel","",[route("done","Done",destination)]))
            publish(api,parent)
            rid=api("run/submit",workflow=parent["id"],input={"value":"start"},idempotencyKey=kind.replace(" ","-"))["runId"]
            result=finish(api,rid,"completed" if kind=="Agent" else "failed")
            child_receipt,=api("execution/children",runId=rid)
            if kind=="Agent":
                tool_result=json.loads(result["result"])
                assert tool_result["status"]=="failure",tool_result
                assert tool_result["failure"]["evidence"]["runId"]==child_receipt["child"],tool_result
            else:
                with sqlite3.connect(state/"xin.db") as db:
                    terminal=json.loads(db.execute("SELECT value FROM block_values WHERE run=? AND name='reply.operation'",(rid,)).fetchone()[0])
                assert terminal["payload"]["evidence"]["runId"]==child_receipt["child"],terminal
    binary=ROOT / "tests/qualification/ModuleAuthoring/bin/Debug/net11.0/ModuleAuthoring"
    with host(state,False,binary=binary) as api:
        background=parallel();background["id"]="running-cancel-join"
        background["rows"][2]=dict(id="left",title="Running operation",kind="Qualification.CooperativeDelay",text="",value=dict(kind="literal",value=60000),
            cancellationSources=["cancel"],routes=[route("Done","Done","join")])
        background["rows"][3]["routes"][0]["to"]="cancel"
        background["rows"].append(row("cancel","Cancel","",[route("done","Done","join")]))
        background["rows"][-2]["value"]=dict(kind="literal",value={"left":"unused","right":"unused"})
        publish(api,background)
        rid=api("run/submit",workflow=background["id"],input={"value":True},idempotencyKey="running-cancel")["runId"]
        question=pending(api,rid,1)[0]
        # The other path must reach human input while the minute-long operation is running.
        answer(api,question)
        assert finish(api,rid,"cancelled")["state"]=="cancelled"
        # A running operation which completes normally retains success even after a request.
        settling=copy.deepcopy(background);settling["id"]="settling-operation"
        settling["rows"][2].update(kind="Qualification.SettlingDelay",value=dict(kind="literal",value=500))
        publish(api,settling)
        rid=api("run/submit",workflow=settling["id"],input={"value":True},idempotencyKey="settling")["runId"]
        question=pending(api,rid,1)[0]
        import time
        time.sleep(.1)
        answer(api,question)
        assert finish(api,rid)["state"]=="completed"
    print("Functional sequence, explicit recovery and strict Join restart passed")


if __name__=="__main__":
    with tempfile.TemporaryDirectory() as state: exercise(Path(state))
