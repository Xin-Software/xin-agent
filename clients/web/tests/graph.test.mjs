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
