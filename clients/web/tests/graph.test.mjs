import test from "node:test";
import assert from "node:assert/strict";
import { Graph } from "../static/graph.mjs";
test("projection preserves named outcomes, loops, parallel branches, pins, bindings, and unknown fields", () => {
  const doc = {
    id: "review",
    start: "gate",
    future: 27,
    rows: [
      {
        id: "gate",
        kind: "Condition",
        routes: [
          { id: "true", label: "true", to: "split" },
          { id: "false", label: "false", to: "$finish" },
        ],
      },
      {
        id: "split",
        kind: "Parallel",
        routes: [
          { id: "left", label: "Review", to: "call", grants: [] },
          { id: "right", label: "Revise", to: "gate" },
        ],
      },
      {
        id: "call",
        kind: "Call workflow",
        tools: ["workflow:review@exact"],
        text: "{{gate.result}}",
        extension: { field: 4 },
        routes: [],
      },
    ],
  };
  const graph = new Graph(doc, []);
  assert.equal(graph.routes().length, 4);
  assert.deepEqual(graph.document, doc);
  graph.route("gate", 1, "call");
  assert.equal(graph.row("gate").routes[0].to, "call");
  assert.equal(doc.rows[0].routes[0].to, "split");
  graph.remove("gate");
  assert.equal(graph.row("split").routes[1].to, null);
});

test("typed Choice options retain stable IDs and independent literal contracts", () => {
  const graph = new Graph({data:{version:2},rows:[]}, [
    {kind:"Choice",fields:["text"],exits:["First","Second"],dynamicExits:true}
  ]);
  const row = graph.add("Choice");
  const id = row.routes[0].id;
  row.routes[0].output = {schema:{type:"integer"},value:42};
  row.routes[1].output = {schema:{type:"null"},value:null};
  row.routes[0].label = "Renamed";
  graph.route(row.id, 1, "$finish");
  const restored = new Graph(JSON.parse(JSON.stringify(graph.document)), []);
  assert.equal(restored.row(row.id).routes[0].id, id);
  assert.equal(restored.row(row.id).routes[0].output.value, 42);
  assert.equal(restored.row(row.id).routes[1].output.value, null);
});

test("explicit boundary template creates one protected Input and an independent Return", async () => {
  const {fromTemplate} = await import("../static/graph.mjs");
  const descriptors = ["Workflow Input","Return"].map(kind => ({kind,fields:[],exits:["done"]}));
  const graph = fromTemplate("Workflow Input and Return", "method", "Method", descriptors);
  const [entry, exit] = graph.document.rows;
  assert.equal(entry.kind, "Workflow Input");
  assert.equal(entry.routes[0].to, exit.id);
  assert.equal(exit.value.source, `ports.${entry.id}.done`);
  assert.equal(exit.outcome, "done");
  assert.equal(graph.document.scheduling, "explicit");
  assert.deepEqual(graph.document.callable.outcomes, [{id:"done",label:"Done",schema:{type:"string"}}]);
  assert.equal(graph.document.data.result, undefined);
  assert.throws(() => graph.add("Workflow Input"));
  assert.throws(() => graph.remove(entry.id));
  const contract = structuredClone(graph.document.callable);
  graph.remove(exit.id);
  assert.deepEqual(graph.document.callable, contract);
});


test("parallel question template synchronises explicitly before returning", async () => {
  const {fromTemplate} = await import("../static/graph.mjs");
  const descriptors = ["Workflow Input","Return","Text input","Join"].map(kind=>({kind,fields:[],exits:["done"]}));
  descriptors.push({kind:"Parallel",fields:[],exits:["Left","Right"],dynamicExits:true});
  const graph=fromTemplate("Parallel questions","parallel","Parallel",descriptors);
  const join=graph.document.rows.find(r=>r.kind==="Join");
  const questions=graph.document.rows.filter(r=>r.kind==="Text input");
  assert.equal(questions.length,2);
  assert.ok(questions.every(r=>r.routes[0].to===join.id));
  assert.equal(graph.row(join.routes[0].to).kind,"Return");
  assert.equal(graph.document.scheduling,"explicit");
});

test("data activities initialize distinct operations and retain array order", () => {
  const kinds=["Construct Object","Construct Array","Format text","Convert","Fallback"];
  const graph=new Graph({data:{version:2,variables:[]},rows:[]},kinds.map(kind=>({kind,fields:[],exits:["done"]})));
  const rows=kinds.map(kind=>graph.add(kind));
  assert.deepEqual(rows.map(r=>r.value.kind),["object","array","template","convert","coalesce"]);
  rows[1].value.items=[{kind:"reference",source:"ports.second.done"},{kind:"literal",value:0},{kind:"optional",source:"ports.first.done",property:"value"}];
  const restored=new Graph(JSON.parse(JSON.stringify(graph.document)),[]);
  assert.deepEqual(restored.row(rows[1].id).value.items,rows[1].value.items);
  assert.equal(restored.row(rows[2].id).responseSchema,undefined);
});

test("relationship views use canonical bindings and cancellation subscriptions", async () => {
  const {relationshipPorts,connectRelationship,disconnectRelationship,sourceFor}=await import("../static/relationships.mjs");
  const row={id:"consumer",kind:"Construct Object",routes:[]};
  connectRelationship(row,"property:count","ports.counter.done","data");
  assert.equal(sourceFor(row,"property:count"),"ports.counter.done");
  assert.throws(()=>connectRelationship(row,"property:count","ports.other.done","data"));
  connectRelationship(row,"cancel","race","cancellation");
  connectRelationship(row,"cancel","race","cancellation");
  connectRelationship(row,"cancel","timeout","cancellation");
  assert.deepEqual(row.cancellationSources,["race","timeout"]);
  disconnectRelationship(row,"cancel","race","cancellation");
  assert.deepEqual(row.cancellationSources,["timeout"]);
  disconnectRelationship(row,"property:count","ports.counter.done","data");
  assert.equal(sourceFor(row,"property:count"),null);
  const ports=relationshipPorts({id:"producer",kind:"Choice",routes:[]},{declaredOutcomes:[{id:"option-id",label:"Renamable",schema:{type:"object",properties:{count:{type:"integer"},optional:{type:"string"}},required:["count"]}}]});
  assert.deepEqual(ports.outputs.map(p=>p.id),["ports.producer.option-id","ports.producer.option-id.count"]);
  assert.deepEqual(relationshipPorts({id:"input",kind:"Workflow Input"},{},"cancellation").inputs,[]);
});
