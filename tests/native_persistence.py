"""Admitted Release workflows; native commit configuration and logging comparison.

Timing decorators are qualification-only. Wall time includes API polling; native
component timings are reported separately. File sizes are not physical writes.
"""
import json
from datetime import datetime
import os
import sqlite3
import sys
import time
from pathlib import Path
from workflow_invocation import host, publish, finish, row, route
from workflow_scheduling import parallel, pending, answer, ref

ROOT = Path(__file__).resolve().parents[1]
BINARY = Path(os.environ.get("XIN_QUALIFICATION_BINARY", ROOT / "tests/qualification/ModuleAuthoring/bin/Release/net11.0/ModuleAuthoring"))


def chain(count):
    rows = [row("entry", "Workflow Input", "", [route("done", "Continue", "step0")])]
    previous = "entry"
    for index in range(count):
        name = f"step{index}"
        rows.append(dict(id=name, title=name, kind="Format text", text="", value=dict(kind="template", value="{{ports." + previous + ".done}}"),
            routes=[route("done", "Done", f"step{index+1}" if index+1 < count else "ret")]))
        previous = name
    rows.append(dict(id="ret", title="Return", kind="Return", text="", outcome="done", value=ref("ports."+previous+".done"), routes=[route("done", "Done", "$finish")]))
    return dict(id=f"chain-{count}", title="Memory chain", start="entry", scheduling="explicit", data=dict(version=2, variables=[]),
        callable=dict(description="Native persistence probe", input=dict(type="schema", contract={"type":"string"}),
            outcomes=[dict(id="done",label="Done",schema={"type":"string"})], grants=[]), rows=rows)


def storage(state):
    result = {}
    for database in ("elsa.db", "xin.db"):
        with sqlite3.connect(state/database) as db:
            result[database] = dict(bytes=(state/database).stat().st_size,
                walBytes=(state/(database+"-wal")).stat().st_size if (state/(database+"-wal")).exists() else 0,
                tables={name: db.execute('SELECT SUM(pgsize) FROM dbstat WHERE name=?',(name,)).fetchone()[0]
                    for name, in db.execute("SELECT name FROM sqlite_master WHERE type='table'")})
    return result


def process_metrics(pid):
    result = {}
    for filename, wanted in (("status", {"VmRSS", "VmHWM"}), ("io", {"read_bytes", "write_bytes"})):
        for line in Path(f"/proc/{pid}/{filename}").read_text().splitlines():
            key, _, value = line.partition(":")
            if key in wanted: result[key] = value.strip()
    return result


def exercise(destination):
    destination.mkdir(parents=True, exist_ok=True)
    samples = []
    for mode, flags in (("current", []), ("default-driver", ["--default-driver"]), ("activity-commits", ["--commit-activity"]), ("reduced-logging", ["--logs-exclude"])):
        if mode not in os.environ.get("XIN_PERSISTENCE_MODES", "current,default-driver,activity-commits,reduced-logging").split(","): continue
        state = destination/mode
        state.mkdir(mode=0o700)
        args = ["--persistence-probe", *flags]
        with host(state, False, binary=BINARY, args=args, configuration={"DOTNET_TieredCompilation":"0"}) as api:
            for count in (2, 8, 16):
                graph = chain(count)
                publish(api, graph)
                for repeat in range(4):
                    before = process_metrics(api.pid)
                    start = time.perf_counter()
                    run = api("run/submit", workflow=graph["id"], input={"value":"x"*4096}, idempotencyKey=f"{count}-{repeat}")["runId"]
                    result = finish(api, run)
                    assert result["result"] == "x"*4096, result
                    with sqlite3.connect(state/"xin.db") as db:
                        events=db.execute("SELECT occurred FROM journal WHERE run=? AND type IN ('execution.started','execution.completed') ORDER BY seq",(run,)).fetchall()
                    execution_ms=(datetime.fromisoformat(events[-1][0])-datetime.fromisoformat(events[0][0])).total_seconds()*1000
                    samples.append(dict(mode=mode, count=count, repeat=repeat, run=run, executionMs=execution_ms, processBefore=before, processAfter=process_metrics(api.pid), wallMs=(time.perf_counter()-start)*1000))
            graph = parallel()
            publish(api,graph)
            run = api("run/submit",workflow=graph["id"],input={"value":True},idempotencyKey="parallel")["runId"]
            questions = pending(api,run,2)
            answer(api,questions[0])
            pending(api,run,1)
        # A fresh process must restore the first branch's native value at the Join.
        with host(state, False, binary=BINARY, args=args, configuration={"DOTNET_TieredCompilation":"0"}) as api:
            answer(api,pending(api,run,1)[0])
            assert finish(api,run)["state"] == "completed"
            samples.append(dict(mode=mode, scenario="parallel-restart", run=run, storage=storage(state)))
        samples.append(dict(mode=mode, events=[json.loads(line) for line in (state/"native-persistence.jsonl").read_text().splitlines()]))
    (destination/"samples.json").write_text(json.dumps(samples,indent=2))
    print(destination/"samples.json",flush=True)


if __name__ == "__main__":
    exercise(Path(sys.argv[1]))
