"""Parent projection invalidation over real SSE and WebSocket transports."""
import json
import tempfile
import urllib.request
from pathlib import Path
import websocket
from workflow_invocation import host, publish, typed_graph, text, ret, caller, waiting, finish
from workflow_authoring import request, ROOT


def exercise(state):
    with host(state, False) as api:
        child = typed_graph('notification-child', [text('first', 'second'), text('second', 'return'), ret('return', 'ports.second.done')])
        published = publish(api, child)
        binding = 'workflow:notification-child@' + published['basis']
        call, returns = caller(api, 'call', 'Call workflow', binding)
        parent = typed_graph('notification-parent', [call] + returns)
        publish(api, parent)
        run = api('run/submit', workflow=parent['id'], input={'value':'question'}, idempotencyKey='notify')['runId']
        first = waiting(api, run)
        def connect_ws():
            ws = websocket.create_connection(api.base.replace('http:', 'ws:') + '/v1/ws', suppress_origin=True,
                header=['Authorization: Bearer ' + api.operator_token], timeout=10)
            request(ws, 'initialize', {})
            # Read the response and initial invalidation in either order.
            ws.send(json.dumps({'jsonrpc':'2.0','id':123,'method':'execution/subscribe','params':{'executionId':run}}))
            return ws
        def change(ws, after=-1):
            while True:
                value=json.loads(ws.recv())
                if value.get('method')=='execution/changed' and value['params']['revision']>after:
                    return value['params']
        def connect_sse():
            return urllib.request.urlopen(urllib.request.Request(api.base+'/v1/executions/'+run+'/changes',
                headers={'Authorization':'Bearer '+api.operator_token}), timeout=10)
        def sse_change(stream, after=-1):
            while True:
                line=stream.readline().decode()
                if line.startswith('data: '):
                    value=json.loads(line[6:])
                    if 'revision' in value and value['revision']>after:return value
        ws=connect_ws()
        with connect_sse() as stream:
            initial_ws=change(ws); initial_sse=sse_change(stream)
            api('interaction/respond', interactionId=first['interactionId'], expectedRevision=1,
                response='first answer', idempotencyKey='answer-first')
            second=waiting(api,run)
            assert second['interactionId']!=first['interactionId']
            updated_ws=change(ws,initial_ws['revision']); updated_sse=sse_change(stream,initial_sse['revision'])
            children=api('execution/children',executionId=run)['items']
            assert children[0]['state']=='suspended',children
            ws.close()
        # Reconnect supplies current committed state even without another mutation.
        ws=connect_ws()
        assert change(ws)['revision']>=updated_ws['revision']
        ws.close()
        with connect_sse() as stream: assert sse_change(stream)['revision']>=updated_sse['revision']
        api('interaction/respond',interactionId=second['interactionId'],expectedRevision=1,
            response='second answer',idempotencyKey='answer-second')
        finish(api,run)
        def get(path):
            with urllib.request.urlopen(urllib.request.Request(api.base+path,
                    headers={'Authorization':'Bearer '+api.operator_token})) as response:
                return json.load(response)
        rpc=api('execution/occurrences',executionId=run)
        rest=get('/v1/executions/'+run+'/occurrences')
        assert rest==rpc,(rest,rpc)
        openapi=json.loads((ROOT/'docs/openapi.json').read_text())['components']['schemas']
        rpcdefs=json.loads((ROOT/'docs/rpc.schema.json').read_text())['$defs']
        for occurrence in rpc['items']:
            for schemas in (openapi,rpcdefs):
                assert set(occurrence)==set(schemas['ActivityOccurrence']['properties']),occurrence
                assert set(occurrence['phases'])==set(schemas['BackgroundPhases']['properties'])
                if occurrence['provenance'] is not None:
                    assert set(occurrence['provenance'])==set(schemas['OccurrenceProvenance']['properties'])
            assert get('/v1/executions/'+run+'/occurrences/'+occurrence['id'])==occurrence
        assert get('/v1/executions/'+run)==api('execution/detail',executionId=run)
    print('Parent SSE/WebSocket invalidation, child resumption and reconnect reconciliation passed')

if __name__=='__main__':
    with tempfile.TemporaryDirectory() as directory:exercise(Path(directory))
