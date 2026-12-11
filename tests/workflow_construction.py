# /// script
# dependencies = ["websocket-client==1.9.0"]
# ///
"""Ordinary data activities, native value checkpoints, and presence across restart."""
import copy
import json
import sqlite3
import tempfile
from pathlib import Path
from workflow_invocation import host, publish, finish, row, route
from workflow_scheduling import pending, answer, ref


def literal(value):
    return dict(kind="literal", value=value)


def graph():
    result={"type":"object","properties":{"items":{"type":"array","items":{"type":"integer"}},"flag":{"type":"boolean"},"empty":{"type":"null"},"text":{"type":"string"},"omitted":{"type":"string"}},"required":["items","flag","empty","text"],"additionalProperties":False}
    return dict(id="construction",title="Explicit construction",start="entry",scheduling="explicit",
        data=dict(version=2,variables=[dict(name="count",scope="run",schema={"type":"integer"},initialValue=0)]),
        callable=dict(description="Construct values",input=dict(type="schema",contract={"type":"string"}),outcomes=[dict(id="done",label="Done",schema=result)],grants=[]),
        rows=[row("entry","Workflow Input","",[route("done","Continue","increment")]),
            dict(id="increment",title="Increment",kind="Set variable",text="",variable="count",op="add",value=literal(1),routes=[route("done","Done","convert")]),
            dict(id="convert",title="Convert",kind="Convert",text="",responseSchema={"type":"integer"},value=dict(kind="convert",to="integer",**{"from":ref("ports.entry.done")}),routes=[route("done","Done","array")]),
            dict(id="array",title="Ordered inputs",kind="Construct Array",text="",responseSchema={"type":"array","items":{"type":"integer"}},value=dict(kind="array",items=[ref("ports.convert.done"),ref("vars.count"),literal(0)]),routes=[route("done","Done","question")]),
            row("question","Text input","Values are checkpointed. Continue?",[route("done","Done","format")]),
            dict(id="format",title="Format text",kind="Format text",text="",value=dict(kind="template",value="Count {{vars.count}}; items {{ports.array.done}}"),routes=[route("done","Done","object")]),
            dict(id="object",title="Construct object",kind="Construct Object",text="",responseSchema=result,value=dict(kind="object",properties={"items":ref("ports.array.done"),"flag":literal(False),"empty":literal(None),"text":ref("ports.format.done")}),routes=[route("done","Done","ret")]),
            dict(id="ret",title="Return",kind="Return",text="",outcome="done",value=ref("ports.object.done"),routes=[route("done","Done","$finish")])])


def exercise(state):
    with host(state,True) as api:
        design=graph()
        publish(api,design)
        rid=api("run/submit",workflow=design["id"],input={"value":"42"},idempotencyKey="construct")["runId"]
        question=pending(api,rid,1)[0]
        with sqlite3.connect(state/"elsa.db") as db:
            snapshot=json.loads(db.execute("SELECT WorkflowState FROM WorkflowInstances WHERE Id=?",(rid,)).fetchone()[0])
            assert "Xin:Values" not in snapshot["properties"]
            contexts=snapshot["activityExecutionContexts"]["$values"]
            owner=next(c for c in contexts if c["properties"].get("Xin:NativeValues")==1)
            slots=owner["properties"]["Variables"]
            values={key[len("xin.value."):]:value["payload"] for key,value in slots.items() if key.startswith("xin.value.") and value is not None}
            assert values["vars.count"]==1 and values["ports.array.done"]==[42,1,0],values
        with sqlite3.connect(state/"xin.db") as db:
            keys=[r[0] for r in db.execute("SELECT name FROM block_values WHERE run=?",(rid,))]
            assert not any(k in ("vars.count","array","convert","entry") or k.startswith("input.") for k in keys),keys
    with host(state,True) as api:
        restored=pending(api,rid,1)[0]
        assert question["interactionId"]==restored["interactionId"]
        answer(api,restored)
        result=finish(api,rid)
        assert result["result"]==dict(items=[42,1,0],flag=False,empty=None,text="Count 1; items [42,1,0]"),result
        source_schema={"type":"object","properties":{"value":{"type":["string","null"]}},"additionalProperties":False}
        for mode in ("optional", "coalesce"):
            output_schema={"type":"array","items":{"type":["string","null"]}} if mode=="optional" else {"type":"string"}
            optional=copy.deepcopy(design)
            optional["id"]="construction-"+mode
            optional["data"]["variables"]=[]
            optional["callable"]["input"]["contract"]=source_schema
            optional["callable"]["outcomes"][0]["schema"]=output_schema
            value=dict(kind=mode,source="ports.entry.done",property="value")
            if mode=="coalesce":value["fallback"]=literal("fallback")
            optional["rows"]=[row("entry","Workflow Input","",[route("done","Continue","construct")]),
                dict(id="construct",title="Construct",kind="Construct Array" if mode=="optional" else "Fallback",text="",responseSchema=output_schema,
                    value=dict(kind="array",items=[value,literal("tail")]) if mode=="optional" else value,routes=[route("done","Done","ret")]),
                dict(id="ret",title="Return",kind="Return",text="",outcome="done",value=ref("ports.construct.done"),routes=[route("done","Done","$finish")])]
            publish(api,optional)
            for i,supplied in enumerate(({}, {"value":None}, {"value":"present"})):
                invocation=api("run/submit",workflow=optional["id"],input={"value":supplied},idempotencyKey=mode+str(i))["runId"]
                expected=(["tail"] if i==0 else [supplied["value"],"tail"]) if mode=="optional" else ("present" if i==2 else "fallback")
                assert finish(api,invocation)["result"]==expected
        # Publication rejects an implicit string-to-integer array item.
        invalid=copy.deepcopy(design)
        invalid["id"]="construction-invalid"
        invalid["rows"][3]["value"]["items"][0]=literal("42")
        saved=api("workflow/manage/save",id=invalid["id"],revision=0,design=invalid)
        findings=api("workflow/manage/check",id=invalid["id"],revision=saved["revision"])
        assert findings["errors"],findings


if __name__=="__main__":
    with tempfile.TemporaryDirectory() as directory:
        exercise(Path(directory))
    print("Construction and native value recovery qualification passed")
