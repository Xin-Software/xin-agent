# /// script
# dependencies = ["websocket-client==1.9.0"]
# ///
"""Native Context-management faults must not reach ordinary operational recovery."""
from pathlib import Path
import tempfile
from workflow_invocation import host, publish, finish, row, route, ret, typed_graph, ref, caller
from workflow_context import graph, context


def exercise(binary=None):
    binary=binary or Path(__file__).resolve().parent/'qualification/ModuleAuthoring/bin/Debug/net11.0/ModuleAuthoring'
    with tempfile.TemporaryDirectory() as tmp,host(Path(tmp),True,binary=binary,args=('--ai',)) as api:
        manager=graph(api,'fault-manager','Custom Inference')
        manager['rows']=[row('entry','Workflow Input','',[route('done','Continue','fault')]),
            dict(row('fault','Qualification.UnexpectedFault','',[route('Done','Done','ret')]),value={'kind':'literal','value':1}),
            dict(ret('ret'),outcome='done',value={'kind':'literal','value':context('unreachable')})]
        version=publish(api,manager)['basis']
        parent=graph(api,'fault-parent','Custom Inference',contextWorkflow={'binding':'workflow:fault-manager@'+version,'outcome':'done'})
        # If a fault is mistakenly wrapped as operational Failure, Return receives it.
        publish(api,parent)
        rid=api('run/submit',workflow='fault-parent',input={'value':context('no request')},idempotencyKey='fault')['runId']
        result=finish(api,rid,'failed')
        assert result.get('result') is None,result
        assert api('usage/get',runId=rid)['calls']==0
        import sqlite3
        with sqlite3.connect(Path(tmp)/'xin.db') as db:
            # No operational continuation may reach the parent's Return occurrence.
            visits=db.execute('select block from activity_occurrences where run=?',(rid,)).fetchall()
            assert ('op',) not in visits,visits
        child=typed_graph('fault-tool',[
            dict(row('fault','Qualification.UnexpectedFault','',[route('Done','Done','ret')]),value={'kind':'literal','value':1}),
            dict(ret('ret'),outcome='done',value={'kind':'literal','value':'unreachable'})])
        binding='workflow:fault-tool@'+publish(api,child)['basis']
        for kind in ('Custom Agent','Managed Agent','Intelligent Dispatch'):
            name=kind.lower().replace(' ','-')+'-fault'
            if kind=='Custom Agent':
                design=graph(api,name,kind,tools=[binding]);value=context('invoke')
            elif kind=='Intelligent Dispatch':
                call,returns=caller(api,'model',kind,binding)
                design=typed_graph(name,[call,*returns]);value='invoke'
            else:
                design=typed_graph(name,[dict(row('model',kind,'',[route('done','Done','ret'),route('operational','Propagate','op')]),tools=[binding],value=ref('ports.entry.done')),ret('ret','ports.model.done'),ret('op')]);value='invoke'
            publish(api,design)
            rid=api('run/submit',workflow=name,input={'value':value},idempotencyKey=name)['runId']
            result=finish(api,rid,'failed')
            assert result.get('result') is None,result
            assert api('usage/get',runId=rid)['calls']==1
            with sqlite3.connect(Path(tmp)/'xin.db') as db:
                assert not db.execute("select 1 from activity_occurrences where run=? and block in ('ret','op')",(rid,)).fetchall()
    print('Native Context-management fault stays outside functional propagation',flush=True)

if __name__=='__main__':
    import sys
    exercise(Path(sys.argv[1]).resolve() if len(sys.argv)>1 else None)
