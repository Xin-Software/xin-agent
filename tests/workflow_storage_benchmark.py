"""Release scaling probe. Trace spans exclude client polling; API wall time does not.
Usage: python3 tests/workflow_storage_benchmark.py /absolute/path/to/Xin.Agent.Service
No providers or external tools. Each configuration has fresh SQLite state.
"""
import json
import os
import sqlite3
import sys
import tempfile
import time
from datetime import datetime
from pathlib import Path
from workflow_invocation import host, publish, finish, row, route
from workflow_scheduling import ref
from record_queries import records


def graph(count, parallel):
    schema = {"type": "object", "properties": {"content": {"type": "string"}}, "required": ["content"], "additionalProperties": False}
    rows = [row("entry", "Workflow Input", "", [route("done", "Continue", "fork" if parallel else "node0")])]
    if parallel:
        rows.append(row("fork", "Parallel", "", [route("branch" + str(i), "Branch " + str(i), "node" + str(i)) for i in range(count)]))
    for i in range(count):
        target = "join" if parallel else ("node" + str(i+1) if i+1 < count else "ret")
        source = "entry" if parallel or i == 0 else "node" + str(i-1)
        rows.append(dict(id="node" + str(i), title="Construct", kind="Construct Object", text="", responseSchema=schema,
                         value=dict(kind="object", properties={"content": ref("ports." + source + ".done.content")}), routes=[route("done", "Done", target)]))
    if parallel:
        rows.append(row("join", "Join", "", [route("done", "Done", "ret")]))
    rows.append(dict(id="ret", title="Return", kind="Return", text="", outcome="done", value=ref("ports.node0.done" if parallel else "ports.node"+str(count-1)+".done"), routes=[route("done", "Done", "$finish")]))
    return dict(id="scaling", title="Scaling", start="entry", scheduling="explicit", data=dict(version=2, variables=[]),
                callable=dict(description="Scaling", input=dict(type="schema", contract=schema), outcomes=[dict(id="done", label="Done", schema=schema)], grants=[]), rows=rows)


def run(binary):
    results=[]
    for parallel,counts in ((False,(8,32,128)),(True,(2,4,8))):
        for count in counts:
            for size in (64,4096):
                print(f"parallel={parallel} count={count} bytes={size}", file=sys.stderr)
                with tempfile.TemporaryDirectory() as directory:
                    state=Path(directory)
                    with host(state,False,binary=binary) as api:
                        try:
                            publish(api,graph(count,parallel))
                        except ValueError as error:
                            if not any(reason in str(error) for reason in ("definition_too_large", "invalid_draft")): raise
                            results.append(dict(parallel=parallel,count=count,payloadBytes=size,rejected=str(error)))
                            continue
                        samples=[]
                        for iteration in range(4):
                            started=time.perf_counter()
                            rid=api("run/submit",workflow="scaling",input={"value":{"content":"x"*size}},idempotencyKey=str(iteration))["runId"]
                            assert finish(api,rid)["result"]["content"]=="x"*size
                            wall=(time.perf_counter()-started)*1000
                            occurrences=records(api,rid)
                            stamps=[datetime.fromisoformat(o[k]) for o in occurrences for k in ("startedAt","updatedAt")]
                            with sqlite3.connect(state/"elsa.db") as db:
                                raw=db.execute("SELECT WorkflowState FROM WorkflowInstances WHERE Id=?",(rid,)).fetchone()[0]
                                snapshot=json.loads(raw)
                            children=Path(f"/proc/{os.getpid()}/task/{os.getpid()}/children").read_text().split()
                            memory=[]
                            for pid in children:
                                fields={line.split(':')[0]:line.split(':')[1].strip() for line in Path(f"/proc/{pid}/status").read_text().splitlines() if ':' in line}
                                memory.append({k:fields.get(k) for k in ("VmRSS","VmHWM")})
                            samples.append(dict(warmup=iteration==0,wallMs=wall,occurrenceSpanMs=(max(stamps)-min(stamps)).total_seconds()*1000,
                                workflowStateBytes=len(raw.encode()),nativeVariableBytes=sum(len(json.dumps(c["properties"].get("Variables",{})).encode()) for c in snapshot.get("activityExecutionContexts",{}).get("$values",[])),
                                databaseBytes=sum(p.stat().st_size for p in state.glob("*.db*")),memory=memory))
                        results.append(dict(parallel=parallel,count=count,payloadBytes=size,samples=samples))
    return results


if __name__ == "__main__":
    print(json.dumps(run(Path(sys.argv[1]).resolve()),indent=2))
