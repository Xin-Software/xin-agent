# /// script
# dependencies = ["websocket-client==1.9.0"]
# ///
"""Explicit native token scheduling: joins, alternatives, restart and scope propagation."""
import copy
import json
import sqlite3
import tempfile
import time
from pathlib import Path
from workflow_invocation import host, publish, finish, row, route


def ref(source):
    return dict(kind="reference", source=source)


def parallel():
    return dict(id="explicit-parallel",title="Parallel questions and strict Join",start="entry",scheduling="explicit",
        data=dict(version=2,variables=[]),
        callable=dict(description="Join independent answers",input=dict(type="schema",contract={"type":"boolean"}),
            outcomes=[dict(id="done",label="Done",schema={"type":"object","properties":{"left":{"type":"string"},"right":{"type":"string"}},"required":["left","right"],"additionalProperties":False})],grants=[]),
        rows=[row("entry","Workflow Input","",[route("done","Continue","fork")]),
            row("fork","Parallel","",[route("left","Left","left"),route("right","Right","right")]),
            row("left","Text input","Left answer?",[route("done","Done","join")]),
            row("right","Text input","Right answer?",[route("done","Done","join")]),
            row("join","Join","",[route("done","Continue","ret")]),
            dict(id="ret",title="Return",kind="Return",text="",outcome="done",value=dict(kind="object",properties={"left":ref("ports.left.done"),"right":ref("ports.right.done")}),routes=[route("done","Done","$finish")])])


def pending(api,rid,count):
    for _ in range(200):
        questions=[q for q in api("interaction/list",runId=rid) if q["state"]=="pending"]
        if len(questions)==count:return questions
        assert api("run/get",runId=rid)["state"] not in ("failed","completed","uncertain"),api("execution/trace",runId=rid)
        time.sleep(.05)
    raise AssertionError((count,questions))


def answer(api,q):
    api("interaction/respond",interactionId=q["interactionId"],expectedRevision=1,idempotencyKey=q["interactionId"],response=q["title"])


def count_visits(api,rid,activity):
    return sum(e["type"]=="block.started" and e.get("activityId")==activity for e in api("execution/trace",runId=rid))


def exercise(state):
    for order in (False,True):
        with host(state,True) as api:
            graph=parallel()
            graph["rows"][0]["routes"][0]["grants"]=["tool/service_name"]
            graph["rows"][1]["routes"][0]["grants"]=["tool/service_name","tool/read_file"]
            graph["rows"][1]["routes"][1]["grants"]=[]
            if not order:published=publish(api,graph)
            rid=api("run/submit",workflow=graph["id"],input={"value":True},idempotencyKey="order-"+str(order))["runId"]
            questions=sorted(pending(api,rid,2),key=lambda q:q["title"],reverse=order)
            answer(api,questions[0])
            remaining=pending(api,rid,1)[0]
            assert count_visits(api,rid,"join")==0
            assert count_visits(api,rid,"ret")==0
            with sqlite3.connect(state/"elsa.db") as db:
                snapshot=json.loads(db.execute("SELECT WorkflowState FROM WorkflowInstances WHERE Id=?",(rid,)).fetchone()[0])
                assert snapshot["properties"]["Flowchart:ExecutionMode"]=="TokenBased"
        # Exercise the crash window after dispatch claims the response but before
        # the native bookmark turn commits its ledger suspension. The durable
        # checkpoint and response receipt must recover even with a running ledger.
        with sqlite3.connect(state/"xin.db") as db:
            db.execute("UPDATE runs SET state='running' WHERE id=?",(rid,))
        # Hard process stop after one branch completed and another remains bookmarked.
        with host(state,True) as api:
            restored=pending(api,rid,1)[0]
            assert restored["interactionId"]==remaining["interactionId"]
            assert restored["description"]==remaining["description"]
            answer(api,restored)
            final=finish(api,rid)
            assert final["result"]==dict(left="Left",right="Right"),final
            assert final["outcome"]=="done"
            assert count_visits(api,rid,"join")==1 and count_visits(api,rid,"ret")==1
            with sqlite3.connect(state/"xin.db") as db:
                scopes={block:json.loads(grants) for block,grants in db.execute("SELECT block,grants FROM resource_scopes WHERE run=?",(rid,))}
                assert scopes["left"]==["tool/service_name"],scopes
                assert scopes["right"]==scopes["join"]==scopes["ret"]==[],scopes
    with host(state,True) as api:
        graph=parallel()
        graph["id"]="explicit-conditional-parallel"
        graph["data"]["variables"]=[dict(name="review",scope="run",schema={"type":"string"})]
        graph["rows"][1]["routes"][1]["to"]="condition"
        graph["rows"][3]["routes"][0]["to"]="assign"
        graph["rows"][-1]["value"]["properties"]["right"]=ref("vars.review")
        graph["rows"] += [dict(id="condition",title="Review needed?",kind="Condition",text="",op="equals",value=ref("ports.entry.done"),right=dict(kind="literal",value=True),
                routes=[route("true","Review","right"),route("false","Skip","skip"),route("operational","Propagate","merge")]),
            dict(id="assign",title="Use review",kind="Set variable",text="",variable="review",op="set",value=ref("ports.right.done"),routes=[route("done","Done","merge")]),
            dict(id="skip",title="Skip review",kind="Set variable",text="",variable="review",op="set",value=dict(kind="literal",value="Skipped"),routes=[route("done","Done","merge")]),
            row("merge","Merge","",[route("done","Done","join")])]
        publish(api,graph)
        for review in (False,True):
            rid=api("run/submit",workflow=graph["id"],input={"value":review},idempotencyKey="conditional-"+str(review))["runId"]
            for q in pending(api,rid,2 if review else 1):answer(api,q)
            assert finish(api,rid)["result"]==dict(left="Left",right="Right" if review else "Skipped")
            assert count_visits(api,rid,"merge")==1 and count_visits(api,rid,"join")==1
        nested=parallel();nested["id"]="explicit-nested-parallel"
        nested["rows"][1]["routes"][0]["to"]="inner"
        nested["rows"][2]["routes"][0]["to"]="inner-join"
        nested["rows"] += [row("inner","Parallel","",[route("a","First","left"),route("b","Second","extra")]),
            row("extra","Text input","Extra?",[route("done","Done","inner-join")]),
            row("inner-join","Join","",[route("done","Done","join")])]
        publish(api,nested)
        rid=api("run/submit",workflow=nested["id"],input={"value":True},idempotencyKey="nested")["runId"]
        questions=pending(api,rid,3)
        for q in [q for q in questions if q["title"]!="Extra"]:answer(api,q)
        extra=pending(api,rid,1)[0]
        assert count_visits(api,rid,"inner-join")==count_visits(api,rid,"join")==0
        answer(api,extra)
        assert finish(api,rid)["result"]==dict(left="Left",right="Right")
        assert count_visits(api,rid,"inner-join")==count_visits(api,rid,"join")==1
        # A handled contract failure is one completed branch, not an implicit cancellation.
        recovered=parallel();recovered["id"]="explicit-recovered-branch"
        recovered["data"]["variables"]=[dict(name="count",scope="run",schema={"type":"integer"}),dict(name="review",scope="run",schema={"type":"string"})]
        recovered["rows"][3]=dict(id="right",title="Convert",kind="Set variable",text="",variable="count",op="set",value=dict(kind="convert",to="integer",**{"from":dict(kind="literal",value="invalid")}),
            routes=[route("done","Converted","success"),route("operational","Recover","recover")])
        recovered["rows"][-1]["value"]["properties"]["right"]=ref("vars.review")
        recovered["rows"] += [dict(id=key,title=key,kind="Set variable",text="",variable="review",op="set",value=dict(kind="literal",value=key),routes=[route("done","Continue","merge")]) for key in ("success","recover")]
        next(r for r in recovered["rows"] if r["id"]=="recover")["recoveryInput"]=dict(kind="literal",value="recover")
        recovered["rows"].append(row("merge","Merge","",[route("done","Continue","join")]))
        publish(api,recovered)
        rid=api("run/submit",workflow=recovered["id"],input={"value":True},idempotencyKey="recover")["runId"]
        answer(api,pending(api,rid,1)[0])
        assert finish(api,rid)["result"]==dict(left="Left",right="recover")
        assert count_visits(api,rid,"join")==1
        unhandled=copy.deepcopy(recovered);unhandled["id"]="explicit-failed-branch"
        unhandled["rows"][3]["routes"]=[route("done","Converted","success")]
        unhandled["rows"]=[r for r in unhandled["rows"] if r["id"]!="recover"]
        publish(api,unhandled)
        rid=api("run/submit",workflow=unhandled["id"],input={"value":True},idempotencyKey="unhandled")["runId"]
        answer(api,pending(api,rid,1)[0])
        finish(api,rid,"failed")
        assert not [q for q in api("interaction/list",runId=rid) if q["state"]=="pending"]
        assert count_visits(api,rid,"join")==count_visits(api,rid,"ret")==1
        rid=api("run/submit",workflow="explicit-parallel",input={"value":True},idempotencyKey="cancel")["runId"]
        pending(api,rid,2)
        api("run/cancel",runId=rid)
        finish(api,rid,"cancelled")
        assert count_visits(api,rid,"join")==count_visits(api,rid,"ret")==0
        # Unsafe execution structures must not publish, including implicit joins.
        for kind,expected in [("Merge","mutually exclusive"),("Text input","explicit Merge")]:
            bad=parallel();bad["id"]="bad-"+kind.replace(" ","-");bad["rows"][4]["kind"]=kind
            saved=api("workflow/manage/save",id=bad["id"],revision=0,design=bad)
            findings=api("workflow/manage/check",id=bad["id"],revision=saved["revision"])["errors"]
            assert any(expected in e for e in findings),findings


if __name__=="__main__":
    with tempfile.TemporaryDirectory() as directory:exercise(Path(directory))
    print("Explicit scheduling and restart qualification passed")
