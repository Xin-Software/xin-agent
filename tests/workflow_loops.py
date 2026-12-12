from record_queries import records
# /// script
# dependencies = ["websocket-client==1.9.0"]
# ///
"""Native While, fresh callable iteration scopes, carried values and pinned recovery."""
import copy
import json
import sqlite3
import tempfile
from pathlib import Path
from workflow_invocation import host, publish, finish, row, route
from workflow_scheduling import pending, ref


def body():
    return dict(id="iteration-body",title="Counter iteration",start="entry",scheduling="explicit",data=dict(version=2,variables=[dict(name="counter",scope="run",schema={"type":"integer"},initialValue=0)]),
        callable=dict(description="One counter iteration",input=dict(type="schema",contract={"type":"integer"}),grants=[],outcomes=[dict(id="repeat",label="Repeat",schema={"type":"integer"}),dict(id="done",label="Done",schema={"type":"integer"})]),
        rows=[row("entry","Workflow Input","",[route("done","Continue","set")]),
            dict(id="set",title="Carry input",kind="Set variable",text="",variable="counter",op="set",value=ref("ports.entry.done"),routes=[route("done","Done","add")]),
            dict(id="add",title="Increment",kind="Set variable",text="",variable="counter",op="add",value=dict(kind="literal",value=1),routes=[route("done","Done","question")]),
            row("question","Text input","Iteration {{vars.counter}}",[route("done","Continue","check")]),
            dict(id="check",title="Finished?",kind="Condition",text="",op="atLeast",value=ref("vars.counter"),right=dict(kind="literal",value=3),routes=[route("true","Done","done"),route("false","Repeat","repeat"),route("operational","Propagate","op-return")]),
            *[dict(id=key,title=key,kind="Return",text="",outcome=key,value=ref("vars.counter"),routes=[route("done","Done","$finish")]) for key in ("repeat","done")],
            dict(id="op-return",title="Propagate",kind="Return",text="",routes=[route("done","Done","$finish")])])


def exercise(state, parallel=False):
    with host(state,True) as api:
        child=body()
        if parallel:
            child["callable"]["grants"]=["tool/service_name"]
            child["rows"][0]["routes"][0]["to"]="authority"
            child["rows"] += [dict(id="authority",title="Iteration restriction",kind="Condition",text="",op="equals",value=ref("ports.entry.done"),right=dict(kind="literal",value=0),routes=[dict(id="true",label="Restrict",to="authority-merge",grants=[]),route("false","Inherit","authority-merge"),route("operational","Propagate","authority-merge")]),
                row("authority-merge","Merge","",[route("done","Continue","set")])]
            next(r for r in child["rows"] if r["id"]=="add")["routes"][0]["to"]="fork"
            next(r for r in child["rows"] if r["id"]=="question")["routes"][0]["to"]="join"
            child["rows"] += [row("fork","Parallel","",[route("left","Left","question"),route("right","Right","review")]),
                row("review","Text input","Review iteration {{vars.counter}}",[route("done","Done","join")]),
                row("join","Join","",[route("done","Continue","check")])]
        published=publish(api,child)
        binding="workflow:"+child["id"]+"@"+published["basis"]
        d=dict(id="native-loop",title="Native loop",start="entry",scheduling="explicit",data=dict(version=2,variables=[]),
            callable=dict(description="Counter loop",input=dict(type="schema",contract={"type":"integer"}),grants=["workflow/iteration-body","tool/service_name"],outcomes=[dict(id="done",label="Done",schema={"type":"integer"})]),
            rows=[row("entry","Workflow Input","",[route("done","Continue","loop")]),
                dict(id="loop",title="Loop",kind="Loop",text="",tools=[binding],repeatOutcome="repeat",value=ref("ports.entry.done"),routes=[]),
                dict(id="ret",title="Return",kind="Return",text="",outcome="done",routes=[route("done","Done","$finish")])])
        contract=api("workflow/manage/contracts",design=d,activity="loop")
        port,=contract["declaredOutcomes"]
        d["rows"][1]["routes"]=[route(port["id"],port["label"],"ret")]
        d["rows"][2]["value"]=ref("ports.loop."+port["id"])
        publish(api,d)
        run=api("run/submit",workflow=d["id"],input={"value":0},idempotencyKey="loop")["runId"]
        first=next(q for q in pending(api,run,2 if parallel else 1) if q["title"]=="Question")
        assert first["description"]=="Iteration 1",first
    with host(state,True) as api:
        restored=next(q for q in pending(api,run,2 if parallel else 1) if q["title"]=="Question")
        assert restored["interactionId"]==first["interactionId"]
        # An update must not replace the pinned body in later iterations.
        updated=copy.deepcopy(child)
        next(r for r in updated["rows"] if r["id"]=="add")["value"]["value"]=99
        publish(api,updated,published["revision"])
        for number in range(1,4):
            questions=pending(api,run,2 if parallel else 1)
            for question in questions:
                expected=("Review iteration " if question["title"]=="Review" else "Iteration ")+str(number)
                assert question["description"]==expected,question
                api("interaction/respond",interactionId=question["interactionId"],expectedRevision=1,idempotencyKey=question["interactionId"],response="continue")
        result=finish(api,run)
        assert result["result"]==3,result
        children=records(api,run,"children")
        assert len(children)==3 and len({c["child"] for c in children})==3,children
        assert [c["outcome"] for c in children]==["repeat","repeat","done"],children
        assert all(api("run/get",runId=c["child"])["workflowVersion"]==published["basis"] for c in children)
        if parallel:
            with sqlite3.connect(state/"xin.db") as db:
                scopes=[]
                for child in children:
                    values={block:json.loads(grants) for block,grants in db.execute("SELECT block,grants FROM resource_scopes WHERE run=?",(child["child"],))}
                    admitted=values[""]
                    scopes.append(sorted(set(admitted).intersection(values.get("set",admitted))))
                assert scopes==[[],["tool/service_name"],["tool/service_name"]],scopes



if __name__=="__main__":
    for parallel in (False,True):
        with tempfile.TemporaryDirectory() as directory:exercise(Path(directory),parallel)
    print("Native callable Loop and pinned iteration recovery passed")
