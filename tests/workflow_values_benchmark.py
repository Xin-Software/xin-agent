"""Local measurements, including transport/polling; not a baseline comparison."""
import json
import os
import statistics
import tempfile
import time
from pathlib import Path
from workflow_invocation import host, publish, finish
from workflow_construction import graph
from record_queries import records, occurrence


def measure(action, count):
    samples=[]
    for _ in range(count):
        start=time.perf_counter()
        action()
        samples.append((time.perf_counter()-start)*1000)
    return dict(samples=len(samples),medianMs=statistics.median(samples),minimumMs=min(samples),maximumMs=max(samples))


def cancellation_measurements():
    from datetime import datetime
    from workflow_background import operation_graph, BINARY
    from workflow_scheduling import pending, answer
    samples=[]
    with tempfile.TemporaryDirectory() as directory,host(Path(directory),False,binary=BINARY) as api:
        design=operation_graph();publish(api,design)
        for number in range(10):
            rid=api("run/submit",workflow=design["id"],input={"value":True},idempotencyKey="cancel-bench-"+str(number))["runId"]
            question=pending(api,rid,1)[0]
            for _ in range(200):
                if any(o["phases"].get("background") is not None for o in occurrence(api,rid,"left")):break
                time.sleep(.01)
            else:raise AssertionError("Background operation did not start")
            # End-to-end request/settlement includes RPC and native completion delivery.
            start=time.perf_counter()
            answer(api,question);finish(api,rid,"cancelled")
            samples.append((time.perf_counter()-start)*1000)
    return dict(samples=len(samples),medianMs=statistics.median(samples),minimumMs=min(samples),maximumMs=max(samples),
        description="Current-only native background cooperative delay: answer request to terminal Cancelled, including transport, polling, native completion delivery and persistence")


def main():
    startup=[]
    rss=[]
    for _ in range(3):
        with tempfile.TemporaryDirectory() as directory:
            start=time.perf_counter()
            with host(Path(directory),True) as api:
                startup.append((time.perf_counter()-start)*1000)
                children=Path(f"/proc/{os.getpid()}/task/{os.getpid()}/children").read_text().split()
                for pid in children:
                    for line in Path(f"/proc/{pid}/status").read_text().splitlines():
                        if line.startswith("VmRSS:"):rss.append(int(line.split()[1]))
    with tempfile.TemporaryDirectory() as directory,host(Path(directory),True) as api:
        design=graph()
        design["rows"]=[r for r in design["rows"] if r["id"]!="question"]
        next(r for r in design["rows"] if r["id"]=="array")["routes"][0]["to"]="format"
        saved=publish(api,design)
        validate=lambda:api("workflow/manage/check",id=design["id"],revision=saved["revision"],published=saved["basis"])
        bindings=lambda:api("workflow/manage/bindings",design=design,activity="ret",schema=design["callable"]["outcomes"][0]["schema"])
        validate();bindings()
        results=dict(validation=measure(validate,30),bindingDiscovery=measure(bindings,30))
        number=0
        def run():
            nonlocal number
            number+=1
            rid=api("run/submit",workflow=design["id"],input={"value":"42"},idempotencyKey="bench-"+str(number))["runId"]
            assert finish(api,rid)["result"]["items"]==[42,1,0]
        run()
        results["constructionWorkflowIncludingPolling"]=measure(run,10)
    return dict(environment="Linux x64 .NET 11 Debug AI fixture host, fresh SQLite, 50ms readiness/polling, loopback WebSocket; no paired baseline",startupMs=startup,rssAtReadinessKiB=rss,**results)


if __name__=="__main__":
    result=main()
    if "--cancellation" in __import__("sys").argv:result["cooperativeCancellation"]=cancellation_measurements()
    print(json.dumps(result,indent=2))
