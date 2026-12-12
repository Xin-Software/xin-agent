from record_queries import records
"""Native typed receipt bookmarks preserve event/delegation state across restart."""
import json, secrets, tempfile, time, threading, uuid
from pathlib import Path
from urllib.request import Request, urlopen
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from workflow_invocation import host, finish


def suspended(api, run):
    for _ in range(200):
        value=api("run/get",runId=run)
        if value["state"]=="suspended": return
        assert value["state"] in ("queued","running","resuming"),(value,records(api,run))
        time.sleep(.05)
    raise AssertionError(value)


with tempfile.TemporaryDirectory() as directory:
    state=Path(directory)
    event_token=secrets.token_hex(32)
    settings={"XIN_EXAMPLE_WORKFLOWS":"1","XIN_EVENT_TOKEN":event_token,"XIN_EVENT_SECRET":secrets.token_hex(32)}
    with host(state,False,configuration=settings) as api:
        run=api("run/submit",workflow="wait-event",input={"value":None},idempotencyKey="wait")["runId"]
        suspended(api,run)
    with host(state,False,configuration=settings) as api:
        suspended(api,run)
        envelope=dict(schemaVersion=1,eventId=uuid.uuid4().hex,timestamp=int(time.time()),runId=run,
            source="configured-source",type="input.available",payload={"value":"Durable typed receipt"})
        req=Request(api.base+"/v1/events",data=json.dumps(envelope).encode(),headers={"Authorization":"Bearer "+event_token,"Content-Type":"application/json","Xin-Timestamp":str(envelope["timestamp"]),"Xin-Event-Id":envelope["eventId"]})
        with urlopen(req) as response: assert response.status==202
        result=finish(api,run)
        assert result["result"]=="Durable typed receipt" and result["outcome"]=="done",result
    print("Typed event bookmark restart and logical string receipt passed")

completed=threading.Event()
starts=[]
class Remote(BaseHTTPRequestHandler):
    def log_message(self,*args): pass
    def reply(self,value):
        body=json.dumps(value).encode();self.send_response(200);self.send_header("Content-Length",str(len(body)));self.end_headers();self.wfile.write(body)
    def do_POST(self):
        starts.append(json.loads(self.rfile.read(int(self.headers["Content-Length"]))));self.reply({"id":"operation-1"})
    def do_GET(self):
        self.reply({"result":"Delegated typed receipt"} if self.path.endswith("/result") else {"state":"done" if completed.is_set() else "pending"})
remote=ThreadingHTTPServer(("127.0.0.1",0),Remote)
threading.Thread(target=remote.serve_forever,daemon=True).start()
try:
    with tempfile.TemporaryDirectory() as directory:
        state=Path(directory);contract=state/"external.json"
        contract.write_text(json.dumps(dict(origin=f"http://127.0.0.1:{remote.server_port}/",create="/tasks",status="/tasks/{id}",result="/tasks/{id}/result",idField="id",stateField="state",resultField="result",completeState="done",failedState="failed")))
        settings={"XIN_EXAMPLE_WORKFLOWS":"1","XIN_EXTERNAL_CONTRACT":str(contract)}
        with host(state,False,configuration=settings) as api:
            run=api("run/submit",workflow="delegate",input={"value":"Perform operation"},idempotencyKey="delegate")["runId"]
            suspended(api,run)
        completed.set()
        with host(state,False,configuration=settings) as api:
            result=finish(api,run)
            assert result["result"]=="Delegated typed receipt" and result["outcome"]=="done",result
            assert len(starts)==1 and starts[0]["input"]=="Perform operation",starts
        print("Typed delegation bookmark restart without redispatch passed")
finally: remote.shutdown()
