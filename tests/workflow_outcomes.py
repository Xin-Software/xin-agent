from record_queries import records
# /// script
# dependencies = ["websocket-client==1.9.0"]
# ///
"""Named workflow outcomes, projected ports and durable receipts on the fixture host."""
import copy
import json
from pathlib import Path
import tempfile

from workflow_invocation import host, publish, finish, waiting, row, route


def literal(value):
    return dict(kind="literal", value=value)


def child_graph():
    graph = dict(id="outcome-child", title="Independent terminal outcomes", start="entry",scheduling="explicit",
        data=dict(version=2, variables=[]),
        callable=dict(description="Choose an independently typed outcome", input=dict(type="schema", contract={"type":"string"}),
            outcomes=[dict(id="accepted",label="Accepted",schema={"type":"object","properties":{"accepted":{"type":"boolean"}},"required":["accepted"],"additionalProperties":False}),
                dict(id="clarify",label="Clarification",schema={"type":"string"}),dict(id="absent",label="Not found",schema={"type":"null"}),
                dict(id="rejected",label="Rejected",schema={"type":"object","properties":{"code":{"type":"string"},"message":{"type":"string"}},"required":["code","message"],"additionalProperties":False})],grants=[]),
        rows=[row("entry","Workflow Input","",[route("done","Continue","choose")]),
            dict(id="choose",title="Select outcome",kind="Choice",text="Choose for {{ports.entry.done}}",routes=[
                dict(id=key,label=key.title(),to="return-"+key,output=dict(schema=schema,value=value))
                for key,schema,value in [("accepted",{"type":"null"},None),("clarify",{"type":"null"},None),("absent",{"type":"null"},None),("rejected",{"type":"null"},None)]]),
            *[dict(id="return-"+key,title="Return "+key,kind="Return",text="",outcome=key,value=literal(value),routes=[route("done","Done","$finish")])
                for key,value in [("accepted",{"accepted":True}),("clarify",'[1,2]'),("absent",None),("rejected",{"code":"declined","message":"Application rejected the proposal."})]]])

    graph["rows"][1]["routes"].append(route("operational","Failure or cancellation","op-return"))
    graph["rows"].append(dict(id="op-return",title="Propagate",kind="Return",text="",routes=[route("done","Done","$finish")]))
    return graph


def parent_graph(api, binding, kind):
    call=dict(id="invoke",title="Invoke",kind=kind,text="",tools=[binding],value=literal("original operation"),routes=[])
    if kind == "Inference":
        call.update(toolAssignmentIds={binding:"review-assignment"},responseSchema={"type":"boolean"})
    graph=dict(id="outcome-parent-"+kind.lower().replace(" ","-"),title="Projected "+kind,start="entry",scheduling="explicit",
        data=dict(version=2,variables=[]), callable=copy.deepcopy(child_graph()["callable"]),
        rows=[row("entry","Workflow Input","",[route("done","Continue","invoke")]),call])
    ports=api("workflow/manage/contracts",design=graph,activity="invoke")["declaredOutcomes"]
    for port in ports:
        # Every projected branch must be handled, including an ordinary Boolean response.
        outcome = next((o["id"] for o in graph["callable"]["outcomes"] if o["schema"] == port["schema"]),None)
        if outcome is None:
            outcome="response"
            graph["callable"]["outcomes"].append(dict(id=outcome,label="Response",schema=port["schema"]))
        call["routes"].append(route(port["id"],port["label"],"ret-"+outcome))
        graph["rows"].append(dict(id="ret-"+outcome,title="Return "+outcome,kind="Return",text="",outcome=outcome,
            value=dict(kind="reference",source="ports.invoke."+port["id"]),routes=[route("done","Done","$finish")]))
    call["routes"].append(route("operational","Failure or cancellation","op-return"))
    graph["rows"].append(dict(id="op-return",title="Propagate",kind="Return",text="",routes=[route("done","Done","$finish")]))
    return graph


def exercise(state):
    with host(state,True) as api:
        child=child_graph()
        published=publish(api,child)
        binding="workflow:outcome-child@"+published["basis"]
        for kind in ("Call workflow","Inference"):
            parent=parent_graph(api,binding,kind)
            publish(api,parent)
            for outcome,expected in [("accepted",{"accepted":True}),("clarify",'[1,2]'),("absent",None),("rejected",{"code":"declined","message":"Application rejected the proposal."})]:
                rid=api("run/submit",workflow=parent["id"],input={"value":"start"},idempotencyKey=kind.replace(" ","-")+outcome)["runId"]
                question=waiting(api,rid)
                assert question["description"]=="Choose for original operation",question
                api("interaction/respond",interactionId=question["interactionId"],expectedRevision=1,idempotencyKey="answer",response=outcome)
                final=finish(api,rid)
                assert (final["outcome"],final["result"])==(outcome,expected),final
                receipt,=records(api,rid,"children")
                assert receipt["outcome"]==outcome,receipt
        # Dynamic callable selection narrows execution without changing declared ports.
        direct=copy.deepcopy(parent)
        direct["id"]="outcome-direct-response"
        call=direct["rows"][1]
        call.pop("responseSchema")
        call["inferenceSettings"]={"tools":literal([])}
        next(o for o in direct["callable"]["outcomes"] if o["id"]=="response")["schema"]={"type":"string"}
        publish(api,direct)
        direct_id=api("run/submit",workflow=direct["id"],input={"value":"start"},idempotencyKey="direct")["runId"]
        final=finish(api,direct_id)
        assert final["outcome"]=="response" and final["result"]=="fixture: original operation",final
        assert not records(api,direct_id,"children")
        # Wrong outcome references and wrong Return types fail server validation.
        bad=copy.deepcopy(parent)
        bad["id"]="outcome-invalid"
        bad["rows"][-1]["value"]=literal(42)
        saved=api("workflow/manage/save",id=bad["id"],revision=0,design=bad)
        assert api("workflow/manage/check",id=bad["id"],revision=saved["revision"])["errors"]
        wrong_path=copy.deepcopy(parent)
        wrong_path["id"]="outcome-wrong-path"
        next(r for r in wrong_path["rows"] if r["id"]=="ret-absent")["value"]=next(r for r in wrong_path["rows"] if r["id"]=="ret-accepted")["value"]
        saved=api("workflow/manage/save",id=wrong_path["id"],revision=0,design=wrong_path)
        findings=api("workflow/manage/check",id=wrong_path["id"],revision=saved["revision"])["errors"]
        assert any("not available" in e for e in findings),findings
        agent=dict(id="outcome-agent",title="Agent receives outcome",start="entry",scheduling="explicit",data=dict(version=2,variables=[]),
            callable=dict(description="Agent receives an application outcome",input=dict(type="schema",contract={"type":"null"}),outcomes=[dict(id="done",label="Done",schema={"type":"string"})],grants=[]),
            rows=[row("entry","Workflow Input","",[route("done","Continue","agent")]),
                dict(id="agent",title="Agent",kind="Agent",text="",tools=[binding],value=literal("original operation"),routes=[route("done","Done","ret")]),
                dict(id="ret",title="Return",kind="Return",text="",outcome="done",value=dict(kind="reference",source="ports.agent.done"),routes=[route("done","Done","$finish")])])
        publish(api,agent)
        rid=api("run/submit",workflow=agent["id"],input={"value":None},idempotencyKey="agent-recovery")["runId"]
        question=waiting(api,rid)
        # A new child revision must not alter the admitted question, outcome or value.
        next(r for r in child["rows"] if r["id"]=="return-clarify")["value"]=literal("changed value")
        child["callable"]["outcomes"][1]["label"]="Renamed clarification"
        updated=publish(api,child,published["revision"])
        assert updated["basis"]!=published["basis"]
    with host(state,True) as api:
        restored=waiting(api,rid)
        assert restored["interactionId"]==question["interactionId"]
        assert restored["description"]==question["description"]
        api("interaction/respond",interactionId=restored["interactionId"],expectedRevision=1,idempotencyKey="resume",response="clarify")
        result=json.loads(finish(api,rid)["result"])
        assert result==dict(outcome="clarify",value='[1,2]'),result
        receipt,=records(api,rid,"children")
        assert receipt["outcome"]=="clarify" and api("run/get",runId=receipt["child"])["workflowVersion"]==published["basis"],receipt


if __name__=="__main__":
    with tempfile.TemporaryDirectory() as directory:
        exercise(Path(directory))
    print("Named outcome and projected callable qualification passed")
