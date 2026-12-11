"""Release in-process fixture comparison, no external provider latency.
Wall time includes 2ms inspection polling; first sample includes cold execution.
Database allocated pages/WAL length are not physical write volume.
"""
import json, os, sqlite3, sys, tempfile, time
from pathlib import Path
from workflow_invocation import host, publish, typed_graph, row, route, ret, ref
from workflow_context import graph, context

def run(binary,destination):
    samples=[]
    for kind,count in [('Managed Inference',1),('Custom Inference',1),('Custom Inference',4),('Custom Inference',16),('Custom Agent',1)]:
        with tempfile.TemporaryDirectory() as tmp:
            state=Path(tmp)
            with host(state,True,binary=binary,configuration={'DOTNET_TieredCompilation':'0','XIN_CAPTURE_EVIDENCE':'false'}) as api:
                name='perf-'+kind.lower().replace(' ','-')+'-'+str(count)
                value=context('x'*512);value['messages']*=count
                if kind=='Managed Inference':
                    design=typed_graph(name,[dict(row('model',kind,'',[route('done','Done','ret')]),value=ref('ports.entry.done')),ret('ret','ports.model.done')]);value='x'*512
                else:design=graph(api,name,kind)
                publish(api,design)
                for iteration in range(10):
                    start=time.perf_counter();rid=api('run/submit',workflow=name,input={'value':value},idempotencyKey=str(iteration))['runId']
                    while True:
                        result=api('run/get',runId=rid)
                        if result['state'] not in ('queued','running','suspended','resuming'):break
                        time.sleep(.002)
                    elapsed=(time.perf_counter()-start)*1000
                    assert result['state']=='completed',result
                    rss={line.split(':')[0]:int(line.split()[1]) for line in Path(f'/proc/{api.pid}/status').read_text().splitlines() if line.startswith(('VmRSS:','VmHWM:'))}
                    storage={}
                    for dbname in ['xin.db','elsa.db']:
                        with sqlite3.connect(state/dbname) as db:
                            storage[dbname]=db.execute('PRAGMA page_count').fetchone()[0]*db.execute('PRAGMA page_size').fetchone()[0]
                            if dbname=='elsa.db':storage['nativeStateBytes']=db.execute('SELECT length(WorkflowState) FROM WorkflowInstances WHERE Id=?',(rid,)).fetchone()[0]
                        wal=state/(dbname+'-wal');storage[dbname+'Wal']=wal.stat().st_size if wal.exists() else 0
                    samples.append(dict(kind=kind,messages=count,iteration=iteration,wallMs=elapsed,rssKiB=rss,storage=storage,usage=api('usage/get',runId=rid)))
    destination.write_text(json.dumps(samples,indent=2)+'\n')
if __name__=='__main__':run(Path(sys.argv[1]).resolve(),Path(sys.argv[2]))
