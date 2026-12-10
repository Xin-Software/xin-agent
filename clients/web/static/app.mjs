import { toolBuilder } from "./tool-builder.mjs";
import { Graph } from "./graph.mjs";
import { editor, canvas, rpc, toolInputs, typeAdministration, responseFields } from "./editor.mjs";
let source,
  refreshTimer,
  epoch = 0;
async function inspection(root, base) {
  const box = root.querySelector("#execution-graph");
  if (!box || box.dataset.loading) return;
  box.dataset.loading = "true";
  const run = box.dataset.run;
  try {
    const result = await rpc(base, "topology", { runId: run });
    if (!result.design) {
      box.replaceWith(
        document.createTextNode(
          "Native definition · Recorded activity is shown below.",
        ),
      );
      return;
    }
    const graph = new Graph(result.design, []);
    const show = (id) => {
      for (const d of root.querySelectorAll("[data-block]"))
        if (d.dataset.block === id) {
          d.open = true;
          d.scrollIntoView({ block: "nearest" });
        }
    };
    const df = canvas(
      box,
      graph,
      {},
      show,
      () => {},
      () => {},
    );
    df.editor_mode = "view";
    for (const node of box.querySelectorAll(".drawflow-node")) {
      node.onclick = () => show(node.dataset.row);
      const content = node.querySelector(".drawflow_content_node");
      const marker = Object.assign(document.createElement("small"), {
        className: "activity-state",
      });
      const labels = content.querySelector(".route-label");
      if (labels) labels.before(marker);
      else content.append(marker);
    }
    let cursor = 0,
      syncing = false;
    const states = new Map(),
      started = new Map(),
      routes = new Set();
    box.updateEvidence = async () => {
      if (syncing) return;
      syncing = true;
      try {
        while (box.isConnected) {
          const page = await rpc(base, "trace", {
            runId: run,
            afterSequence: cursor,
          });
          if (!page.length) break;
          for (const event of page) {
            if (event.sequence <= cursor)
              throw Error("Journal cursor did not advance");
            cursor = event.sequence;
            const {
              activityId: id,
              type: kind,
              occurredAt: time,
              occurrenceId: occurrence,
            } = event;
            if (!graph.row(id)) continue;
            const exit = event.payload?.exit;
            if (kind === "block.routed") {
              routes.add(id + "|" + exit);
              states.set(id, "Routed");
            }
            if (kind === "activity.started") {
              started.set(id, { occurrence, time: Date.parse(time) });
              states.set(id, "Running");
            }
            if (kind === "activity.waiting") states.set(id, "Waiting");
            if (kind === "activity.failed") states.set(id, "Failed");
            if (kind === "activity.completed") {
              const start = started.get(id);
              const ms =
                start?.occurrence === occurrence
                  ? Date.parse(time) - start.time
                  : NaN;
              started.delete(id);
              states.set(
                id,
                "Completed" +
                  (Number.isFinite(ms) && ms >= 0 ? " · " + ms + " ms" : ""),
              );
            }
          }
          if (page.length < 64) break;
        }
      } catch (e) {
        if (box.isConnected) {
          box.setAttribute("aria-label", "Execution graph · trace unavailable");
          const msg = document.createElement("p");
          msg.textContent = e.message;
          box.after(msg);
        }
      } finally {
        syncing = false;
      }
      for (const visit of root.querySelectorAll("[data-block]"))
        if (!states.has(visit.dataset.block))
          states.set(visit.dataset.block, "Visited");
      for (const node of box.querySelectorAll(".drawflow-node"))
        node.querySelector(".activity-state").textContent =
          states.get(node.dataset.row) || "No recorded visit";
      for (const node of box.querySelectorAll(".drawflow-node"))
        df.updateConnectionNodes(node.id);
      for (const line of box.querySelectorAll(".connection")) {
        const cls = [...line.classList],
          idx =
            Number(cls.find((c) => c.startsWith("node_out_node-"))?.slice(14)) -
            1,
          port = Number(cls.find((c) => c.startsWith("output_"))?.slice(7)) - 1;
        const row = graph.document.rows[idx];
        line.classList.toggle(
          "traversed",
          !!row && routes.has(row.id + "|" + row.routes[port]?.id),
        );
      }
    };
    await box.updateEvidence();
  } catch (e) {
    box.replaceWith(document.createTextNode(e.message));
  }
}
function init() {
  source?.close();
  clearTimeout(refreshTimer);
  refreshTimer = null;
  const current = ++epoch;
  const root = document.querySelector("#workspace");
  if (!root) return;
  const base = root.dataset.base;
  for (const panel of root.querySelectorAll("[data-value-schema]")) responseFields(panel);
  const typePanel = root.querySelector("[data-type-admin]");
  if (typePanel) typeAdministration(typePanel, base).catch(error=>{typePanel.textContent=error.message;});
  toolBuilder(root.querySelector("[data-tool-builder]"));
  for (const panel of root.querySelectorAll("[data-tool-inputs]")) {
    const prompt = panel.closest("form").querySelector("textarea[name=prompt]");
    const row = { text: prompt.value };
    function renderInputs() {
      panel.replaceChildren();
      toolInputs(panel, JSON.parse(panel.dataset.toolInputs), row, [], () => { prompt.value = row.text; }, renderInputs, false);
    }
    renderInputs();
    prompt.closest("label").hidden = true;
  }
  if (root.querySelector("#author"))
    editor(root.querySelector("#author"), base).catch(
      (e) => (document.querySelector("#feedback").textContent = e.message),
    );
  inspection(root, base);
  let snap = root.querySelector("#snapshot");
  if (!snap?.dataset.stream) return;
  source = new EventSource(
    base + "/events/" + encodeURIComponent(snap.dataset.stream),
  );
  let previewText = "", previewLabel = "";
  function showPreview() {
    const panel = snap.querySelector("[data-assistant-preview]");
    if (!panel) return;
    panel.hidden = !previewText;
    panel.querySelector("h3").textContent = previewLabel;
    panel.querySelector("p").textContent = previewText;
  }
  source.addEventListener("preview", event => {
    if (current !== epoch) return;
    const data = JSON.parse(event.data);
    previewText = data.text;
    previewLabel = data.kind === "process.preview" ? "Process output" : "Response in progress";
    showPreview();
  });
  let busy = false,
    again = false;
  async function refresh() {
    if (current !== epoch) return;
    if (busy) {
      again = true;
      return;
    }
    busy = true;
    try {
      const response = await fetch(location.href, {
        headers: { "HX-Target": "workspace" },
      });
      if (!response.ok) return;
      const next = new DOMParser()
        .parseFromString(await response.text(), "text/html")
        .querySelector("#snapshot");
      if (!next || current !== epoch) return;
      // Keep a partially answered request intact until the user leaves the field.
      if (
        snap.contains(document.activeElement) &&
        document.activeElement.matches("input,textarea,select")
      ) {
        document.activeElement.addEventListener("blur", schedule, {
          once: true,
        });
        return;
      }
      const open = [...snap.querySelectorAll("details[open]")].map(
        (x) => x.id || x.dataset.block,
      );
      const existing = snap.querySelector("#execution-graph");
      const slot = next.querySelector("#execution-graph");
      if (existing && slot && existing.dataset.run === slot.dataset.run)
        slot.replaceWith(existing);
      snap.replaceWith(next);
      snap = next;
      showPreview();
      for (const d of snap.querySelectorAll("details"))
        if (open.includes(d.id || d.dataset.block)) d.open = true;
      if (existing?.updateEvidence) await existing.updateEvidence();
      else await inspection(root, base);
      if (!next.dataset.stream) source.close();
    } finally {
      busy = false;
      if (again) {
        again = false;
        schedule();
      }
    }
  }
  function schedule() {
    if (current !== epoch || refreshTimer) return;
    refreshTimer = setTimeout(() => {
      refreshTimer = null;
      refresh();
    }, 120);
  }
  source.addEventListener("snapshot", schedule);
  source.addEventListener("terminal", () => {
    source.close();
    schedule();
  });
  source.addEventListener("reconnect", () => {
    if (!snap.querySelector(".reconnect")) {
      const p = document.createElement("p");
      p.className = "reconnect";
      p.textContent = "Connection interrupted · Reconnecting…";
      snap.prepend(p);
    }
  });
  source.onopen = schedule;
}
document.addEventListener("click", (e) => {
  const b = e.target.closest("[data-confirm]");
  if (b && !confirm(b.dataset.confirm)) e.preventDefault();
});
document.addEventListener("input", (e) => {
  if (e.target.matches("[data-filter]"))
    document
      .querySelectorAll("[data-filter-item]")
      .forEach(
        (n) =>
          (n.hidden = !n.textContent
            .toLowerCase()
            .includes(e.target.value.toLowerCase())),
      );
});
document.addEventListener("change", async (e) => {
  if (e.target.matches("[data-attachment]")) {
    const f = e.target.files[0];
    if (!f) return;
    if (f.size > 8192) {
      alert("Choose a text file up to 8 KiB.");
      return;
    }
    const form = e.target.form;
    form.elements.name.value = f.name;
    form.elements.text.value = await f.text();
  }
});
document.addEventListener("htmx:afterSwap", init);
document.addEventListener("htmx:responseError", (e) => {
  const msg = document.createElement("p");
  msg.className = "alert";
  msg.setAttribute("role", "alert");
  msg.textContent = e.detail.xhr.responseText;
  document.querySelector("#workspace").prepend(msg);
});
window.addEventListener("pagehide", () => {
  source?.close();
  clearTimeout(refreshTimer);
  epoch++;
});
window.addEventListener("pageshow", (e) => {
  if (e.persisted) location.reload();
});
init();
