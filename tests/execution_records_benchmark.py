"""Controlled Release record/history comparison; no provider latency.
Run with BASELINE_BINARY CANDIDATE_BINARY DESTINATION. Retains raw samples.
Measures process RSS, query/turn wall time and database allocation, not physical writes.
"""
import json
import os
import sqlite3
import sys
import time
from pathlib import Path
from workflow_invocation import host, publish
from workflow_storage_benchmark import graph


def snapshot(state):
    result = {}
    for name in ('xin.db', 'elsa.db'):
        with sqlite3.connect(state / name) as db:
            tables = {r[0] for r in db.execute("SELECT name FROM sqlite_master WHERE type='table'")}
            for table in ('journal','payloads','block_visits','visit_inputs','activity_occurrences','occurrence_evidence','ActivityExecutionRecords','WorkflowExecutionLogRecords'):
                if table in tables:
                    count = db.execute('SELECT count(*) FROM '+table).fetchone()[0]
                    result[table] = count
            result[name+'AllocatedBytes'] = db.execute('PRAGMA page_count').fetchone()[0] * db.execute('PRAGMA page_size').fetchone()[0]
        result[name+'WalBytes'] = (state/(name+'-wal')).stat().st_size if (state/(name+'-wal')).exists() else 0
    return result


def run(baseline, candidate, destination):
    destination.mkdir(parents=True)
    samples = []
    for label, binary, evidence, diagnostics in [('baseline',baseline,True,True),('records-diagnostics',candidate,True,True),('records',candidate,True,False),('records-no-evidence',candidate,False,False)]:
        for parallel, count in [(False,2),(False,16),(True,4)]:
            for size in (64,4096):
                state=destination/f'{label}-{parallel}-{count}-{size}';state.mkdir(mode=0o700)
                with host(state,False,binary=binary,configuration={'DOTNET_TieredCompilation':'0','XIN_CAPTURE_EVIDENCE':str(evidence).lower(),'XIN_ENGINE_DIAGNOSTICS':str(diagnostics).lower()}) as api:
                    publish(api, graph(count,parallel))
                    for index in range(8):
                        started=time.perf_counter()
                        rid=api('run/submit',workflow='scaling',input={'value':{'content':'x'*size}},idempotencyKey=str(index))['runId']
                        while True:
                            result=api('run/get',runId=rid)
                            if result['state'] not in ('queued','running','resuming'):break
                            time.sleep(.002)
                        elapsed=(time.perf_counter()-started)*1000
                        assert result['state']=='completed',result
                        query=time.perf_counter()
                        for _ in range(10):
                            if label=='baseline':api('execution/trace',runId=rid)
                            else:api('execution/occurrences',executionId=rid,limit=100)
                        query=(time.perf_counter()-query)*1000/10
                        rss={line.split(':')[0]:int(line.split()[1]) for line in Path(f'/proc/{api.pid}/status').read_text().splitlines() if line.startswith(('VmRSS:','VmHWM:'))}
                        samples.append(dict(configuration=label,parallel=parallel,count=count,payloadBytes=size,iteration=index,wallMs=elapsed,queryMs=query,processKiB=rss,storage=snapshot(state)))
                (destination/'samples.json').write_text(json.dumps(samples,indent=2))
    print(destination/'samples.json')

if __name__=='__main__':run(Path(sys.argv[1]).resolve(),Path(sys.argv[2]).resolve(),Path(sys.argv[3]).resolve())
