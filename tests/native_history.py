"""Shadow native history probes. Keeps all production governance/evidence enabled.

Release measurements isolate log configuration and semantic journal projection;
no replacement architecture or physical write-volume claim is implied.
"""
import json
import os
import sqlite3
import sys
import time
from pathlib import Path
from native_persistence import BINARY, chain, storage, process_metrics
from workflow_invocation import host, publish, finish
from workflow_scheduling import parallel, pending, answer


def records(state, run):
    with sqlite3.connect(state/'elsa.db') as db:
        db.row_factory=sqlite3.Row
        return [dict(r) for r in db.execute('SELECT * FROM ActivityExecutionRecords WHERE WorkflowInstanceId=? ORDER BY StartedAt,Id',(run,))]


def exercise(destination):
    destination.mkdir(parents=True)
    samples=[]
    structured=os.environ.get('XIN_HISTORY_STRUCTURED')=='1'
    value={'messages':[{'role':'user','content':'x'*2048},{'role':'assistant','content':'y'*2048}]} if structured else 'x'*4096
    schema={'type':'object','properties':{'messages':{'type':'array','items':{'type':'object','properties':{'role':{'type':'string'},'content':{'type':'string'}},'required':['role','content'],'additionalProperties':False}}},'required':['messages'],'additionalProperties':False}
    for mode, extra in [('baseline',['--logs-exclude']),('native-include',[]),('semantic-exclude',['--logs-exclude','--history-probe']),('semantic-include',['--history-probe'])]:
        state=destination/mode; state.mkdir(mode=0o700)
        args=['--persistence-probe',*extra]
        with host(state,False,binary=BINARY,args=args,configuration={'DOTNET_TieredCompilation':'0'}) as api:
            for count in (2,16):
                design=chain(count)
                if structured:
                    design['callable']['input']['contract']=schema
                    design['callable']['outcomes'][0]['schema']=schema
                    for index,step in enumerate(design['rows'][1:-1]):
                        previous='entry' if index==0 else f'step{index-1}'
                        step.update(kind='Construct Object',responseSchema=schema,value={'kind':'object','properties':{'messages':{'kind':'reference','source':f'ports.{previous}.done.messages'}}})
                publish(api,design)
                for repeat in range(4):
                    start=time.perf_counter()
                    run=api('run/submit',workflow=f'chain-{count}',input={'value':value},idempotencyKey=f'{count}-{repeat}')['runId']
                    assert finish(api,run)['result']==value
                    elapsed=(time.perf_counter()-start)*1000
                    history=records(state,run)
                    assert len({r['Id'] for r in history})==len(history)
                    transformations=[r for r in history if r['ActivityId'].startswith('step')]
                    assert len(transformations)==count
                    assert all(not r.get('SerializedOutputs') for r in transformations), 'slots unexpectedly became native outputs'
                    for r in transformations:
                        payload=json.loads(r.get('SerializedPayload') or '{}')
                        assert ('xinProbe' in payload)==(mode=='semantic-include'), (mode,payload)
                    with sqlite3.connect(state/'xin.db') as db:
                        visits=db.execute('SELECT visit FROM block_visits WHERE run=?',(run,)).fetchall()
                        assert all(v[0] in {r['Id'] for r in history} for v in visits)
                        events=db.execute('SELECT type,count(*) FROM journal WHERE run=? GROUP BY type',(run,)).fetchall()
                    query=time.perf_counter()
                    for _ in range(20): records(state,run)
                    query_ms=(time.perf_counter()-query)*1000/20
                    samples.append(dict(mode=mode,structured=structured,count=count,repeat=repeat,run=run,wallMs=elapsed,queryMs=query_ms,process=process_metrics(api.pid),journalCounts=dict(events),nativeRecords=history if repeat==3 else len(history)))
            publish(api,parallel())
            run=api('run/submit',workflow=parallel()['id'],input={'value':True},idempotencyKey='parallel')['runId']
            questions=pending(api,run,2)
            before=records(state,run)
            answer(api,questions[0]); pending(api,run,1)
        with host(state,False,binary=BINARY,args=args,configuration={'DOTNET_TieredCompilation':'0'}) as api:
            after=records(state,run)
            assert {r['Id'] for r in before}<={r['Id'] for r in after}
            answer(api,pending(api,run,1)[0]); assert finish(api,run)['state']=='completed'
            with sqlite3.connect(state/'elsa.db') as db:
                semantic=db.execute("SELECT count(*) FROM WorkflowExecutionLogRecords WHERE EventName='XinProbe'").fetchone()[0]
            assert (semantic>0)==('semantic' in mode)
            samples.append(dict(mode=mode,scenario='parallel-restart',semanticEvents=semantic,storage=storage(state),records=records(state,run)))
        if (state/'history-notifications.jsonl').exists():
            notifications=[json.loads(s) for s in (state/'history-notifications.jsonl').read_text().splitlines()]
            assert any(n['phase']=='activation' and not n['persisted'] for n in notifications)
            assert any(n['phase']=='committed' for n in notifications)
            samples.append(dict(mode=mode,notifications=notifications))
        samples.append(dict(mode=mode,instrumentation=[json.loads(s) for s in (state/'native-persistence.jsonl').read_text().splitlines()]))
    (destination/'samples.json').write_text(json.dumps(samples,indent=2))
    print(destination/'samples.json')


if __name__=='__main__': exercise(Path(sys.argv[1]))
