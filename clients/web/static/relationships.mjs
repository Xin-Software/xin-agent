// These are projections of existing bindings/subscriptions, never a second graph document.
const cancellable = row => !["Workflow Input","Return","Parallel","Join","Merge","Wait for settlement"].includes(row.kind);
export function relationshipPorts(row, contract = {}, mode = "data") {
  if (mode === "cancellation") return {
    inputs:cancellable(row) ? [{id:"cancel",label:"Cancellation request"}] : [],
    outputs:["Cancel","Race"].includes(row.kind) ? [{id:row.id,label:"Cancel subscribers"}] : []
  };
  const outputs=[];
  function output(source,label,schema,depth=0) {
    outputs.push({id:source,label:label+" · "+(schema.type || "named"),schema});
    if(depth>=12 || Array.isArray(schema.type))return;
    for(const key of schema.required || []) if(schema.properties?.[key])
      output(source+"."+key,label+"."+key,schema.properties[key],depth+1);
  }
  for(const port of contract.declaredOutcomes || []) output(`ports.${row.id}.${port.id}`,port.label,port.schema);
  if(row.routes.some(route=>route.id==="failed") && contract.failure) output(`ports.${row.id}.failed`,"Failure",contract.failure);
  const inputs=[];
  if(contract.input) {
    inputs.push({id:"value",label:"Value · "+(contract.input.type || "named"),schema:contract.input});
    if(contract.input.type==="object") for(const [key,schema] of Object.entries(contract.input.properties || {}))
      inputs.push({id:"property:"+key,label:key+" · "+(schema.type || "named"),schema});
  }
  return {inputs,outputs};
}
export function sourceFor(row, input) {
  const binding=input==="value" ? row.value : row.value?.kind==="object" ? row.value.properties?.[input.slice(9)] : null;
  return binding?.kind==="reference" ? binding.source : null;
}
export function connectRelationship(row, input, source, mode) {
  if(mode==="cancellation") {
    row.cancellationSources=[...new Set([...(row.cancellationSources || []),source])];
    return;
  }
  if(input==="value") {
    if(row.value && sourceFor(row,input)!==source) throw Error("This input already has a value. Clear it in the inspector before connecting another source.");
    row.value={kind:"reference",source};
  } else {
    if(row.value && row.value.kind!=="object") throw Error("Select object construction in the inspector before connecting property inputs.");
    row.value ||= {kind:"object",properties:{}};
    const key=input.slice(9);
    if(row.value.properties[key] && sourceFor(row,input)!==source) throw Error("This property already has a value. Clear it in the inspector first.");
    row.value.properties[key]={kind:"reference",source};
  }
}
export function disconnectRelationship(row,input,source,mode) {
  if(mode==="cancellation") {
    row.cancellationSources=(row.cancellationSources || []).filter(id=>id!==source);
    if(!row.cancellationSources.length) delete row.cancellationSources;
  } else if(sourceFor(row,input)===source) {
    if(input==="value")delete row.value;
    else delete row.value.properties[input.slice(9)];
  }
}
export function relationshipCanvas(container, graph, contracts, mode, positions, select, connect, disconnect, move) {
  const df=new Drawflow(container);df.reroute=false;df.start();
  // Removing an activity is a graph operation, not a relationship edit. Keep it
  // available in the inspector while preventing Drawflow-only node deletion.
  df.removeNodeId=()=>{};
  container.classList.add("relationships",mode);
  const ids=new Map(), reverse=new Map(), ports=new Map();
  let painting=true;
  function text(parent,tag,value) {const element=document.createElement(tag);element.textContent=value;parent.append(element);}
  graph.document.rows.forEach((row,index)=>{
    const p=relationshipPorts(row,contracts[row.id],mode);ports.set(row.id,p);
    const card=document.createElement("div");text(card,"strong",row.title);text(card,"small",mode==="data"?"Typed data":"Cancellation");
    for(const port of p.inputs)text(card,"div","← "+port.label);
    for(const port of p.outputs)text(card,"div",port.label+" →");
    const at=positions[row.id] || [35+(index%3)*320,65+Math.floor(index/3)*250];
    const id=df.addNode("relationship",p.inputs.length,p.outputs.length,...at,"activity",{},card.outerHTML);
    ids.set(row.id,id);reverse.set(String(id),row.id);
    const node=container.querySelector("#node-"+id);node.dataset.row=row.id;node.onclick=()=>select(row.id);
    for(const [side,values] of [["input",p.inputs],["output",p.outputs]]) values.forEach((port,i)=>{
      const handle=node.querySelector(`.${side}_${i+1}`);handle.title=port.label;handle.dataset.port=port.id;handle.setAttribute("aria-label",port.label);
    });
  });
  for(const row of graph.document.rows) for(const [i,input] of ports.get(row.id).inputs.entries()) {
    const sources=mode==="cancellation" ? row.cancellationSources || [] : [sourceFor(row,input.id)].filter(Boolean);
    for(const source of sources)for(const producer of graph.document.rows) {
      const out=ports.get(producer.id).outputs.findIndex(port=>port.id===source);
      if(out>=0)df.addConnection(ids.get(producer.id),ids.get(row.id),"output_"+(out+1),"input_"+(i+1));
    }
  }
  painting=false;
  for(const [event,handler] of [["connectionCreated",connect],["connectionRemoved",disconnect]])df.on(event,edge=>{
    if(painting)return;
    const producer=reverse.get(String(edge.output_id)),target=reverse.get(String(edge.input_id));
    const output=ports.get(producer)?.outputs[Number(edge.output_class.slice(7))-1];
    const input=ports.get(target)?.inputs[Number(edge.input_class.slice(6))-1];
    if(output && input)handler(target,input,output.id);
  });
  df.on("nodeMoved",id=>{const node=df.getNodeFromId(id);move(reverse.get(String(id)),[node.pos_x,node.pos_y]);});
  return df;
}
