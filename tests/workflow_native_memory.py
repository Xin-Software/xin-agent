from record_queries import records
"""Native slot corruption must stop restoration before downstream execution."""
import json
import sqlite3
import tempfile
from pathlib import Path
from workflow_construction import graph
from workflow_authoring import ROOT
from workflow_invocation import host, publish
from workflow_scheduling import pending, answer


def working_state(state, run):
    """Compare authoritative values/declarations, allowing lifecycle diagnostics to change."""
    with sqlite3.connect(state/"elsa.db") as db:
        snapshot=json.loads(db.execute("SELECT WorkflowState FROM WorkflowInstances WHERE Id=?",(run,)).fetchone()[0])
    return {
        "legacy": snapshot["properties"].get("Xin:Values"),
        "owners": [{"id": c["id"], "variables": c["properties"].get("Variables"),
                    "format": c["properties"].get("Xin:NativeValues"),
                    "declarations": c.get("dynamicVariables")}
                   for c in snapshot["activityExecutionContexts"]["$values"]
                   if "Variables" in c["properties"]]
    }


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
        original=working_state(state,run)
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
            trace=records(api,run)
            assert not any(e.get("activityId") in ("format","object","ret") for e in trace),(mode,trace)
        assert working_state(state,run)==original, (mode,"failed restore overwrote authoritative working state")
    print("Native slot corruption, declaration integrity and incompatible-state rejection passed")


def native_history_count(state, run):
    with sqlite3.connect(state/"elsa.db") as db:
        return db.execute("SELECT count(*) FROM WorkflowExecutionLogRecords WHERE WorkflowInstanceId=?",(run,)).fetchone()[0]


def serialization_failure(state):
    binary=ROOT/"tests/qualification/ModuleAuthoring/bin/Debug/net11.0/ModuleAuthoring"
    with host(state,False,binary=binary,args=("--fail-native-save",)) as api:
        design=graph();design["id"]="save-integrity"
        # Keep the invocation memory alive at a second suspension boundary.
        design["rows"][5].update(kind="Text input",text="Second question")
        design["rows"][5].pop("value")
        publish(api,design)
        run=api("run/submit",workflow=design["id"],input={"value":"42"},idempotencyKey="save")["runId"]
        question=pending(api,run,1)[0]
        original=working_state(state,run)
        history_before=native_history_count(state,run)
        checkpoint_before=api("execution/detail",executionId=run)["nativeCheckpointObservedAt"]
        assert checkpoint_before is not None, "missing successful initial checkpoint observation"
        occurrences_before={r["id"]: r for r in records(api,run)}
        (state/"fail-save").touch()
        answer(api,question)
        import time
        for _ in range(200):
            result=api("run/get",runId=run)
            if result["state"] in ("failed","interrupted","uncertain"): break
            time.sleep(.05)
        else: raise AssertionError(result)
        assert (state/"fail-save.observed").exists(), "serialization fault was not exercised"
        execution=api("execution/detail",executionId=run)
        assert execution["nativeCheckpointObservedAt"]==checkpoint_before, execution
        assert execution["status"] in ("failed","interrupted","uncertain"), execution
        assert execution["resultCase"] != "success", execution
        observations=records(api,run)
        assert any(r != occurrences_before.get(r["id"]) for r in observations), observations
    assert working_state(state,run)==original, "failed save overwrote durable values"
    print("Native serialization failure preserves authoritative persisted state; history records", history_before, "->", native_history_count(state,run))


if __name__=="__main__":
    with tempfile.TemporaryDirectory() as state: exercise(Path(state))
    with tempfile.TemporaryDirectory() as state: serialization_failure(Path(state))
