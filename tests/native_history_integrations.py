"""Inspect native/Xin ownership after existing integration qualification journeys.

These are Debug correctness observations, not controlled throughput comparisons.
Only counts and identities are exported; prompt/receipt payloads stay in temp state.
"""
import json
import sqlite3
import sys
import time
from pathlib import Path
from workflow_invocation import exercise as invocation
from workflow_loops import exercise as loops
from workflow_background import exercise as background
from native_persistence import storage


def inspect(state):
    with sqlite3.connect(state/'xin.db') as db:
        runs=[dict(id=r[0],state=r[1]) for r in db.execute('SELECT id,state FROM runs')]
        visits=set(r[0] for r in db.execute('SELECT visit FROM block_visits'))
        counts={t:db.execute('SELECT count(*) FROM '+t).fetchone()[0] for t in ('journal','payloads','block_visits','visit_inputs','attempts','model_prompts','local_calls','invocations','block_questions')}
    with sqlite3.connect(state/'elsa.db') as db:
        occurrences=[dict(id=r[0],run=r[1],activity=r[2],status=r[3]) for r in db.execute('SELECT Id,WorkflowInstanceId,ActivityId,Status FROM ActivityExecutionRecords')]
        events=dict(db.execute('SELECT EventName,count(*) FROM WorkflowExecutionLogRecords GROUP BY EventName'))
    native={r['id'] for r in occurrences}
    return dict(runs=runs,counts=counts,occurrences=occurrences,events=events,visitsWithoutNativeRecord=sorted(visits-native),storage=storage(state))


def exercise(destination):
    destination.mkdir(parents=True)
    samples=[]
    for name,operation in [('agent-child',lambda p:invocation(p,'Managed Agent')),('inference-child',lambda p:invocation(p,'Intelligent Dispatch')),('loop-parallel',lambda p:loops(p,True)),('background',background)]:
        state=destination/name;state.mkdir(mode=0o700)
        start=time.perf_counter();operation(state)
        samples.append(dict(scenario=name,wallSeconds=time.perf_counter()-start,inspection=inspect(state)))
        (destination/'samples.json').write_text(json.dumps(samples,indent=2))
    print(destination/'samples.json')


if __name__=='__main__':exercise(Path(sys.argv[1]))
