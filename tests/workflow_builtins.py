"""Built-in examples use the same editable typed contracts as authored workflows."""
import tempfile
from pathlib import Path
from workflow_invocation import host, finish
from workflow_scheduling import pending


def exercise(state):
    with host(state,True,configuration={"XIN_EXAMPLE_WORKFLOWS":"1"}) as api:
        catalogue=api("workflow/manage/list")
        for name in ("echo","text","structured","confirm","choice"):
            record=api("workflow/manage/get",id=name)
            assert record["design"]["scheduling"]=="explicit",record
            assert any(key.startswith("workflow:"+name+"@") for key in catalogue["callables"]),catalogue["callables"]
            run=api("run/submit",workflow=name,input={"value":"Question"},idempotencyKey=name)["runId"]
            value="Question"
            if name!="echo":
                question=pending(api,run,1)[0]
                value={"summary":"Reviewed","accepted":False} if name=="structured" else "answer" if name=="text" else True if name=="confirm" else "first"
                response="approve" if name=="confirm" else value
                api("interaction/respond",interactionId=question["interactionId"],expectedRevision=1,idempotencyKey=name+"-answer",response=response)
            result=finish(api,run)
            assert result["result"]==value and result["outcome"]=="done",result
            print(name,"editable and typed execution passed")

        for name in ("agent","inference","chain","classified","composed","routed","parallel-review","synthesized-review","budget-review","tool-loop","live-agent"):
            record=api("workflow/manage/get",id=name)
            assert record["design"]["scheduling"]=="explicit",record
            run=api("run/submit",workflow=name,input={"value":"Review the proposal"},idempotencyKey=name)["runId"]
            result=finish(api,run)
            assert result["outcome"]=="done",result
            print(name,"typed execution passed")
        test=api("workflow/manage/tool-test-session",tool="service_name")
        run=api("run/submit",sessionId=test["sessionId"],input={"value":{}},idempotencyKey="admin-tool")["runId"]
        result=finish(api,run)
        assert result["result"]=="xin-agent" and result["outcome"]=="done",result
        print("Administrative native tool test uses typed Input/Return")

if __name__=="__main__":
    with tempfile.TemporaryDirectory() as state:exercise(Path(state))
