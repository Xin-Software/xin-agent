// The source document owns every executable field. Drawflow IDs and coordinates
// exist only in the projection. Never serialize Drawflow's internal export.
// Kind is the persisted Elsa identifier. Presentation labels never change it.
export function activityLabel(kind) {
  return kind === "Xin.InvokeTool" ? "Tool Call" : kind;
}

export class Graph {
  constructor(document, descriptors) {
    this.document = structuredClone(document);
    this.descriptors = new Map(descriptors.map((d) => [d.kind, d]));
  }
  row(id) {
    return this.document.rows.find((r) => r.id === id);
  }
  routes() {
    return this.document.rows.flatMap((r) =>
      r.routes.map((exit, i) => ({
        source: r.id,
        port: i + 1,
        destination: exit.to,
        label: exit.label,
      })),
    );
  }
  route(id, port, target) {
    const exit = this.row(id)?.routes[port - 1];
    if (!exit || (target && target !== "$finish" && !this.row(target)))
      throw Error("Unknown route");
    exit.to = target;
  }
  add(kind) {
    if (kind === "Workflow Input" && this.document.rows.some(r => r.kind === kind))
      throw Error("A workflow has exactly one Workflow Input.");
    const d = this.descriptors.get(kind);
    if (!d) throw Error("Activity unavailable");
    const id = crypto.randomUUID().slice(0, 8);
    const row = {
      id,
      kind,
      title: activityLabel(kind),
      text: d.configuration?.some(f => f.resourceType === "tool") ? "{}" : d.fields.includes("model") ? "{{input}}" : "",
      routes: d.exits.map((label) => ({
        id: d.dynamicExits ? crypto.randomUUID().slice(0, 8) : label,
        label,
        to: kind === "Return" ? "$finish" : null,
      })),
    };
    if (d.fields.includes("op"))
      row.op = d.fields.includes("variable") ? "set" : "equals";
    if (d.configuration?.length)
      row.configuration = Object.fromEntries(
        d.configuration.map((f) => [f.name, f.default]),
      );
    if (this.document.data) {
      row.text = "";
      if (d.fields.includes("model")) row.model = "";
      if (kind === "Intelligent Dispatch") {
        row.toolAssignmentIds = {};
        row.routes = [];
      }
      if (["Construct Object", "Construct Array", "Convert", "Fallback", "Format text"].includes(kind)) {
        if (kind !== "Format text") row.responseSchema = kind === "Construct Object"
          ? {type:"object",properties:{},required:[],additionalProperties:false}
          : kind === "Construct Array" ? {type:"array",items:{type:"string"}} : {type:"string"};
        row.value = kind === "Construct Object" ? {kind:"object",properties:{}}
          : kind === "Construct Array" ? {kind:"array",items:[]}
          : kind === "Format text" ? {kind:"template",value:""}
          : kind === "Fallback" ? {kind:"coalesce",source:"",property:"",fallback:{kind:"literal",value:""}}
          : {kind:"convert",to:"json-text",from:{kind:"literal",value:""}};
      }
      if (kind === "Choice")
        for (const route of row.routes) route.output = {schema:{type:"string"},value:""};
    }
    if (!this.document.rows.length) this.document.start = id;
    this.document.rows.push(row);
    return row;
  }
  remove(id) {
    if (this.row(id)?.kind === "Workflow Input") throw Error("Workflow Input cannot be removed.");
    this.document.rows = this.document.rows.filter((r) => r.id !== id);
    for (const row of this.document.rows)
      for (const exit of row.routes) if (exit.to === id) exit.to = null;
    if (this.document.start === id) this.document.start = "";
  }
}
export const templates = {
  Blank: [],
  "Workflow Input and Return": [],
  "Parallel questions": [["Parallel"],["Text input"],["Join"]],
  "Counter iteration": [["Set variable"],["Condition"]],
  "Human approval": [["Confirmation"]],
  "Conversational agent": [["Managed Agent"]],
  "Single inference": [["Managed Inference"]],
  "Independent review": [["Managed Inference"]],
};

export function fromTemplate(name, id, title, descriptors) {
  if (!Object.hasOwn(templates,name)) throw Error("Unknown workflow template");
  const g = new Graph({id,title,start:"",rows:[],scheduling:"explicit",data:{version:2,variables:[]},
    callable:{description:title,input:{type:"schema",contract:{type:"string"}},outcomes:[{id:"done",label:"Done",schema:{type:"string"}}],grants:[]}},descriptors);
  const entry=g.add("Workflow Input"), exit=g.add("Return");
  const reference=(row,port=row.routes[0].id)=>({kind:"reference",source:`ports.${row.id}.${port}`});
  const link=(source,target)=>{source.routes[0].to=target.id;};
  const operational=(source)=>{
    const terminal=g.add("Return");terminal.title="Propagate failure or cancellation";
    source.routes.push({id:"operational",label:"Failure or cancellation",to:terminal.id});
  };
  exit.outcome="done";exit.value=reference(entry);link(entry,exit);
  if(name==="Parallel questions") {
    const fork=g.add("Parallel"),left=g.add("Text input"),right=g.add("Text input"),join=g.add("Join");
    Object.assign(left,{title:"Left answer",text:"Left answer?"});
    Object.assign(right,{title:"Right answer",text:"Right answer?"});
    link(entry,fork);fork.routes[0].to=left.id;fork.routes[1].to=right.id;
    link(left,join);link(right,join);link(join,exit);
    exit.value={kind:"template",value:`Left: {{ports.${left.id}.done}}; right: {{ports.${right.id}.done}}`};
  } else if(name==="Human approval") {
    g.document.callable.outcomes[0].schema={type:"boolean"};
    const confirm=g.add("Confirmation"),rejected=g.add("Return");
    confirm.value={kind:"template",value:`Approve {{ports.${entry.id}.done}}?`};
    link(entry,confirm);
    confirm.routes.find(r=>r.id==="approve").to=exit.id;
    confirm.routes.find(r=>r.id==="reject").to=rejected.id;
    exit.value=reference(confirm,"approve");rejected.outcome="done";rejected.value=reference(confirm,"reject");
    operational(confirm);
  } else if(name==="Counter iteration") {
    g.document.callable.input.contract={type:"integer"};
    g.document.callable.outcomes=[{id:"done",label:"Finished",schema:{type:"integer"}},{id:"repeat",label:"Repeat",schema:{type:"integer"}}];
    g.document.data.variables=[{name:"count",scope:"run",schema:{type:"integer"},initialValue:0}];
    const set=g.add("Set variable"),add=g.add("Set variable"),condition=g.add("Condition"),repeat=g.add("Return");
    Object.assign(set,{variable:"count",op:"set",value:reference(entry)});
    Object.assign(add,{variable:"count",op:"add",value:{kind:"literal",value:1}});
    Object.assign(condition,{op:"atLeast",value:{kind:"reference",source:"vars.count"},right:{kind:"literal",value:3}});
    link(entry,set);link(set,add);link(add,condition);
    condition.routes.find(r=>r.id==="true").to=exit.id;
    condition.routes.find(r=>r.id==="false").to=repeat.id;
    exit.value={kind:"reference",source:"vars.count"};repeat.outcome="repeat";repeat.value=structuredClone(exit.value);
    operational(condition);
  } else if(["Conversational agent","Single inference","Independent review"].includes(name)) {
    const model=g.add(name==="Conversational agent" ? "Managed Agent" : "Managed Inference");
    model.value=reference(entry);model.tools=[];
    if(name==="Conversational agent") {model.title="Assistant";model.history=true;}
    link(entry,model);link(model,exit);exit.value=reference(model);
    if(name==="Independent review") {
      const review=g.add("Managed Inference");review.tools=[];
      review.value={kind:"template",value:`Review this response: {{ports.${model.id}.${model.routes[0].id}}}`};
      link(model,review);link(review,exit);exit.value=reference(review);
    }
  }
  return g;
}
