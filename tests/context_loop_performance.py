# /// script
# dependencies = ["websocket-client==1.9.0"]
# ///
"""HTTP fixture, durable callable tool loop, native queue timeline and concurrency."""
import json, os, socket, sqlite3, sys, tempfile, time
from pathlib import Path
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from threading import Thread
from workflow_invocation import host,publish,typed_graph,ret,ref,row,route
from workflow_context import graph,context
from context_queue_performance import counters,memory


def run(binary,destination,probe=False):
    samples=[];events=[]
    class Provider(BaseHTTPRequestHandler):
        protocol_version='HTTP/1.1'
        def setup(self):
            super().setup()
            self.connection.setsockopt(socket.IPPROTO_TCP,socket.TCP_NODELAY,1)
        def log_message(self,*args):pass
        def do_POST(self):
            start=time.perf_counter_ns();body=json.loads(self.rfile.read(int(self.headers['Content-Length'])))
            turns=int(body['model'].split('-')[-1]) if body['model'].startswith('loop-') else 1
            completed=sum(m['role']=='tool' for m in body['messages'])
            if body['model']=='manager':message={'role':'assistant','content':body['messages'][-1]['content']}
            elif completed+1<turns:
                message={'role':'assistant','tool_calls':[{'id':'call-'+str(completed),'type':'function','function':{'name':body['tools'][0]['function']['name'],'arguments':'{"input":"ok"}'}}]}
            else:message={'role':'assistant','content':'done'}
            payload=json.dumps({'id':'r','object':'chat.completion','created':1700000000,'model':body['model'],'choices':[{'index':0,'message':message,'finish_reason':'tool_calls' if 'tool_calls' in message else 'stop'}],'usage':{'prompt_tokens':8,'completion_tokens':4,'total_tokens':12}}).encode()
            self.send_response(200);self.send_header('Content-Type','application/json');self.send_header('Content-Length',str(len(payload)));self.end_headers();self.wfile.write(payload)
            events.append(dict(phase='provider',model=body['model'],startNs=start,endNs=time.perf_counter_ns()))
    class FixtureServer(ThreadingHTTPServer):
        request_queue_size=128
    with FixtureServer(('127.0.0.1',0),Provider) as server:
        Thread(target=server.serve_forever,daemon=True).start()
        for throttle in map(int, os.environ.get("CONTEXT_THROTTLES", "500,50,10,0").split(",")):
            with tempfile.TemporaryDirectory() as tmp:
                state=Path(tmp);profiles=state/'models.json';limits=state/'limits.json'
                profiles.write_text(json.dumps([dict(Id='m'+str(n),Provider='openai',Model='loop-'+str(n),Workflows=['loop-'+str(n)],SimulatorPort=server.server_port,ContextBytes=12000) for n in (1,5,10,20)]+[dict(Id='manager',Provider='openai',Model='manager',Workflows=['identity-manager'],SimulatorPort=server.server_port)]))
                limits.write_text(json.dumps(dict(Calls=64,CumulativeInput=1048576,CumulativeOutput=16384,Activities=512,Tools=64,ReuseSettledReservations=True)))
                config={'XIN_MODEL_PROFILES':str(profiles),'XIN_LIMITS':str(limits),'DOTNET_TieredCompilation':'0','XIN_CAPTURE_EVIDENCE':'false','XIN_BOOKMARK_THROTTLE_MS':str(throttle),'XIN_EXECUTION_SLOTS':'4'}
                with host(state,True,binary=binary,args=('--ai','--completion-probe') if probe else (),configuration=config) as api:
                    child=typed_graph('echo',[ret('ret','ports.entry.done')]);revision=publish(api,child)['basis'];binding='workflow:echo@'+revision
                    manager=graph(api,'identity-manager','Custom Inference');manager['rows']=[row('entry','Workflow Input','',[route('done','Continue','ret')]),ret('ret','ports.entry.done')]
                    if os.environ.get('CONTEXT_MANAGER')=='inference':
                        manager['rows']=[row('entry','Workflow Input','',[route('done','Continue','manage')]),dict(row('manage','Managed Inference','',[route('done','Done','ret'),route('operational','Propagate','op')]),model='manager',responseSchema={'type':'context'},value={'kind':'template','value':'{{input}}'}),ret('ret','ports.manage.done'),ret('op')]
                        manager['callable']['grants']=['model/manager','provider/openai']
                    managed=publish(api,manager)['basis']
                    for n in map(int, os.environ.get("CONTEXT_ITERATIONS", "1,5,10,20").split(",")):
                        design=graph(api,'loop-'+str(n),'Custom Agent',model='m'+str(n),tools=[binding])
                        if n==10:design['rows'][1]['contextWorkflow']={'binding':'workflow:identity-manager@'+managed,'outcome':'done'}
                        publish(api,design)
                        for iteration in range(3):
                            before=counters(api.pid);start=time.perf_counter_ns();first=len(events)
                            rid=api('run/submit',workflow=design['id'],input={'value':context('objective')},idempotencyKey=f'n{n}-{iteration}')['runId']
                            while True:
                                result=api('run/get',runId=rid)
                                if result['state'] not in ('queued','running','resuming','suspended'):break
                                time.sleep(.002)
                            end=time.perf_counter_ns();after=counters(api.pid)
                            assert result['state']=='completed',result
                            samples.append(dict(throttleMs=throttle,requests=n,iteration=iteration,run=rid,startNs=start,endNs=end,wallMs=(end-start)/1e6,memoryKiB=memory(api.pid),counters={k:after[k]-before[k] for k in before},provider=events[first:],usage=api('usage/get',runId=rid)))
                        destination.write_text(json.dumps(samples,indent=2)+'\n')
                    # A burst of independent owners, sharing the same native queue/locks.
                    start=time.perf_counter_ns();runs=[api('run/submit',workflow='loop-5',input={'value':context('concurrent')},idempotencyKey='burst-'+str(i))['runId'] for i in range(8)]
                    pending=set(runs);results=[]
                    while pending:
                        for rid in list(pending):
                            result=api('run/get',runId=rid)
                            if result['state'] not in ('queued','running','resuming','suspended'):
                                results.append(result);pending.remove(rid)
                        time.sleep(.002)
                    samples.append(dict(throttleMs=throttle,kind='burst',executions=8,requests=40,wallMs=(time.perf_counter_ns()-start)/1e6,results=results))
                with sqlite3.connect(state/'xin.db') as db:
                    db.row_factory=sqlite3.Row
                    records={name:[dict(r) for r in db.execute(query)] for name,query in [('attempts','select id,run,started,settled,state,provider,model,duration from attempts'),('runs','select id,workflow,state,created,updated from runs')]}
                    destination.with_name(destination.stem+f'-records-{throttle}.json').write_text(json.dumps(records,indent=2)+'\n')
                destination.with_name(destination.stem+f'-service-{throttle}.log').write_text((state/'service.log').read_text())
                if probe:
                    destination.with_name(destination.stem+f'-timeline-{throttle}.jsonl').write_text((state/'completion-timeline.jsonl').read_text())
            destination.write_text(json.dumps(samples,indent=2)+'\n')
if __name__=='__main__':run(Path(sys.argv[1]).resolve(),Path(sys.argv[2]),'--probe' in sys.argv)
