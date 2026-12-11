"""Native slot corruption must stop restoration before downstream execution."""
import copy
import json
import sqlite3
import tempfile
from pathlib import Path
from workflow_construction import graph
from workflow_invocation import host, publish, finish
from workflow_scheduling import pending, answer


def corrupt(state, run, mode):
    with sqlite3.connect(state/"elsa.db") as db:
        snapshot=json.loads(db.execute("SELECT WorkflowState FROM WorkflowInstances WHERE Id=?",(run,)).fetchone()[0])
        owner=next(c for c in snapshot["activityExecutionContexts"]["$values"] if c["properties"].get("Xin:NativeValues")==1)
        slots=owner["properties"]["Variables"]
        if mode=="missing": del slots["xin.value.ports.array.done"]
        elif mode=="case": slots["xin.value.ports.array.done"]["case"]="unrecognised"
        elif mode=="declaration": owner["dynamicVariables"]["$values"][0]["typeName"]="UnknownDevelopmentType"
        elif mode=="format": owner["properties"]["Xin:NativeValues"]=999
        elif mode=="missing-format": del owner["properties"]["Xin:NativeValues"]
        elif mode=="checkpoint": snapshot["properties"]["Xin:Values"]="{}"
        db.execute("UPDATE WorkflowInstances SET WorkflowState=? WHERE Id=?",(json.dumps(snapshot),run))


def exercise(state):
    for mode in ("missing","case","declaration","format","missing-format","checkpoint"):
        with host(state,False) as api:
            design=graph();design["id"]="integrity-"+mode
            publish(api,design)
            run=api("run/submit",workflow=design["id"],input={"value":"42"},idempotencyKey=mode)["runId"]
            pending(api,run,1)
        corrupt(state,run,mode)
        with host(state,False) as api:
            # Admission of an existing interaction must not make malformed state usable.
            questions=api("interaction/list",runId=run)
            if any(q["state"]=="pending" for q in questions):
                try: answer(api,next(q for q in questions if q["state"]=="pending"))
                except ValueError: pass
            for _ in range(200):
                result=api("run/get",runId=run)
                if result["state"] in ("failed","interrupted","uncertain"): break
                import time
                time.sleep(.05)
            else: raise AssertionError((mode,result))
            trace=api("execution/trace",runId=run)
            assert not any(e["type"]=="block.started" and e.get("activityId") in ("format","object","ret") for e in trace),(mode,trace)
    print("Native slot corruption, declaration integrity and incompatible-state rejection passed")


if __name__=="__main__":
    with tempfile.TemporaryDirectory() as state: exercise(Path(state))
