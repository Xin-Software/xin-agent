"""Publish the actual web client templates through authoritative server validation."""
import json,subprocess,sys,tempfile
from pathlib import Path
sys.path.insert(0,str(Path.cwd()/'tests'))
from workflow_invocation import host,publish
with tempfile.TemporaryDirectory() as folder:
 with host(Path(folder),True) as api:
  descriptors=api('workflow/manage/list')['blocks']
  code="import {templates,fromTemplate} from './clients/web/static/graph.mjs'; let s='';for await(const c of process.stdin)s+=c;console.log(JSON.stringify(Object.keys(templates).map((name,i)=>fromTemplate(name,'template-'+i,name,JSON.parse(s)).document)));"
  graphs=json.loads(subprocess.check_output(['node','--input-type=module','-e',code],input=json.dumps(descriptors).encode()))
  for graph in graphs:
   for row in graph['rows']:
    if row['kind'] in ('Managed Agent','Managed Inference','Intelligent Dispatch'):row['model']='default'
   assert graph['data']['version']==2 and graph['scheduling']=='explicit'
   assert sum(r['kind']=='Workflow Input' for r in graph['rows'])==1
   assert graph['callable']['outcomes'] and 'output' not in graph['callable']
   publish(api,graph)
   print(graph['title'],'published')
  for name in ['local-review','convert-count','bounded-comparison','optional-summary','choice-ports','explicit-boundary','named-outcomes','parallel-join','construct-values','best-effort-race','counter-iteration','retry-count-iteration']:
   graph=json.loads((Path('examples/typed-workflows')/(name+'.json')).read_text())
   publish(api,graph)
   print('Reference',name,'published')
