# /// script
# dependencies = ["websocket-client==1.9.0"]
# ///
"""Controlled native completion throttle experiment. Run against Release binaries.
Client polling is unchanged at 2ms. CPU ticks and /proc I/O are process counters;
SQLite file sizes are not physical write volume. Warmup excluded by consumers.
"""
import json, os, sys, tempfile, time
from pathlib import Path
from workflow_invocation import host, publish
from workflow_context import graph, context


def counters(pid):
    stat=Path(f'/proc/{pid}/stat').read_text().split()
    io=dict(line.split(': ') for line in Path(f'/proc/{pid}/io').read_text().splitlines())
    return dict(cpuTicks=int(stat[13])+int(stat[14]),readBytes=int(io['read_bytes']),writeBytes=int(io['write_bytes']),readCalls=int(io['syscr']),writeCalls=int(io['syscw']))


def memory(pid):
    return {line.split(':')[0]:int(line.split()[1]) for line in Path(f'/proc/{pid}/status').read_text().splitlines() if line.startswith(('VmRSS:','VmHWM:'))}


def run(binary,destination):
    samples=[]
    for throttle in map(int, os.environ.get("CONTEXT_THROTTLES", "500,50,10,0").split(",")):
        with tempfile.TemporaryDirectory() as tmp:
            state=Path(tmp)
            with host(state,True,binary=binary,configuration={'DOTNET_TieredCompilation':'0','XIN_CAPTURE_EVIDENCE':'false','XIN_BOOKMARK_THROTTLE_MS':str(throttle)}) as api:
                for kind in ('Custom Inference','Custom Agent'):
                    name=kind.lower().replace(' ','-');publish(api,graph(api,name,kind))
                    for iteration in range(12):
                        before=counters(api.pid);start=time.perf_counter_ns()
                        rid=api('run/submit',workflow=name,input={'value':context('immediate')},idempotencyKey=f'{name}-{iteration}')['runId']
                        admitted=time.perf_counter_ns()
                        while True:
                            result=api('run/get',runId=rid)
                            if result['state'] not in ('queued','running','suspended','resuming'):break
                            time.sleep(.002)
                        end=time.perf_counter_ns();after=counters(api.pid)
                        assert result['state']=='completed',result
                        samples.append(dict(throttleMs=throttle,kind=kind,iteration=iteration,wallMs=(end-start)/1e6,admissionMs=(admitted-start)/1e6,memoryKiB=memory(api.pid),counters={k:after[k]-before[k] for k in before},usage=api('usage/get',runId=rid)))
                before=counters(api.pid);time.sleep(5);after=counters(api.pid)
                samples.append(dict(throttleMs=throttle,kind='idle',seconds=5,counters={k:after[k]-before[k] for k in before}))
        destination.write_text(json.dumps(samples,indent=2)+'\n')
if __name__=='__main__':run(Path(sys.argv[1]).resolve(),Path(sys.argv[2]))
