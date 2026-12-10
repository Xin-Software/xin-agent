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
        to: "$finish",
      })),
    };
    if (d.fields.includes("op"))
      row.op = d.fields.includes("variable") ? "set" : "equals";
    if (d.configuration?.length)
      row.configuration = Object.fromEntries(
        d.configuration.map((f) => [f.name, f.default]),
      );
    if (this.document.data) row.text = "";
    if (!this.document.rows.length) this.document.start = id;
    this.document.rows.push(row);
    return row;
  }
  remove(id) {
    this.document.rows = this.document.rows.filter((r) => r.id !== id);
    for (const row of this.document.rows)
      for (const exit of row.routes) if (exit.to === id) exit.to = null;
    if (this.document.start === id) this.document.start = "";
  }
}
export const templates = {
  Blank: [],
  "Typed workflow": [],
  "Typed counter": [["Set variable","Increment retry count",""],["Condition","Reached the threshold?",""]],
  "Human approval": [
    ["Text input", "Request", "What needs approval?"],
    ["Confirmation", "Review request", "Approve {{input}}?"],
  ],
  "Conversational agent": [
    ["Text input", "Message", "Your message"],
    ["Agent", "Assistant", "{{input}}"],
  ],
  "Single inference": [
    ["Text input", "Request", "What should the model process?"],
    ["Inference", "Generate response", "{{input}}"],
  ],
  "Independent review": [
    ["Text input", "Request", "What should be reviewed?"],
    ["Inference", "Generate", "{{input}}"],
    ["Inference", "Review", "Review this response: {{input}}"],
  ],
  "Callable workflow": [["Text input", "Message", "Enter text to return"]],
};
export function fromTemplate(name, id, title, descriptors, provider, model) {
  const g = new Graph({ id, title, start: "", rows: [] }, descriptors);
  let previous;
  for (const [kind, label, text] of templates[name]) {
    const row = g.add(kind);
    Object.assign(row, { title: label, text });
    if (kind === "Agent" || kind === "Inference")
      Object.assign(row, { provider, model, history: kind === "Agent" });
    if (previous) previous.routes[0].to = row.id;
    previous = row;
  }
  if (name === "Typed workflow" || name === "Typed counter")
    g.document.data = {version:2,variables:[],result:{type:name === "Typed counter" ? "integer" : "string"}};
  if (name === "Typed counter") {
    g.document.data.variables.push({name:"retryCount",scope:"run",schema:{type:"integer"},initialValue:0});
    const [add,check]=g.document.rows;
    Object.assign(add,{variable:"retryCount",op:"add",value:{kind:"literal",value:1}});
    Object.assign(check,{op:"atLeast",value:{kind:"reference",source:"vars.retryCount"},right:{kind:"literal",value:3}});
    check.routes.find(r=>r.id==="true").return={kind:"reference",source:"vars.retryCount"};
    check.routes.find(r=>r.id==="false").to=add.id;
  }
  if (name === "Callable workflow")
    g.document.callable = {
      description: "Return the supplied text",
      input: { type: "string" },
      output: { type: "string" },
      grants: [],
    };
  return g;
}
