import {dataEditor} from "./data-editor.mjs";
import { Graph, activityLabel, templates, fromTemplate } from "./graph.mjs";

export function el(tag, text, attrs = {}) {
  const n = document.createElement(tag);
  if (text != null) n.textContent = text;
  for (const [k, v] of Object.entries(attrs)) n.setAttribute(k, v);
  return n;
}
function button(text, fn) {
  const b = el("button", text, { type: "button" });
  b.onclick = async () => {
    try {
      await fn();
    } catch (e) {
      const status = b.closest("[data-tool-builder]")?.querySelector("[data-builder-status]") ||
        b.closest("[data-type-admin]")?.querySelector("[role=status]");
      if (status) status.textContent = e.message;
      else feedback(e.message);
    }
  };
  return b;
}
function feedback(message) {
  const area = document.querySelector("#feedback");
  if (area) area.textContent = message;
}
function group(parent, title) {
  const d = el("details");
  d.append(el("summary", title));
  parent.append(d);
  return d;
}
function field(
  parent,
  name,
  value,
  set,
  { type = "text", options, list, min, max, multiple = false } = {},
) {
  const label = el("label", name);
  const n = el(options ? "select" : type === "long" ? "textarea" : "input");
  n.setAttribute("aria-label", name);
  label.append(n);
  parent.append(label);
  if (options) {
    n.multiple = multiple;
    for (const opt of options) {
      const [title, v] = Array.isArray(opt) ? opt : [opt, opt];
      const o = el("option", title);
      o.value = v;
      o.selected = multiple ? (value || []).includes(v) : value === v;
      n.append(o);
    }
  } else {
    if (type !== "long") n.type = type;
    if (type === "checkbox") n.checked = !!value;
    else n.value = value ?? "";
    if (min != null) {
      if (type === "number") n.min = min;
      else if (type === "text" || type === "long") n.minLength = min;
    }
    if (max != null) {
      if (type === "number") n.max = max;
      else if (type === "text" || type === "long") n.maxLength = max;
    }
  }
  if (list) {
    const dl = el("datalist");
    dl.id = "values-" + crypto.randomUUID();
    for (const v of list) dl.append(el("option", null, { value: v }));
    n.setAttribute("list", dl.id);
    label.append(dl);
  }
  if (type === "number") {
    // Compare decimal spellings before converting the control to a JSON number.
    const normalized = (text) => {
      const [mantissa, exponent = "0"] = text.toLowerCase().split("e");
      const [whole, fraction = ""] = mantissa.replace(/^[-+]/, "").split(".");
      const digits = (whole + fraction).replace(/^0+/, "");
      if (!digits) return "0";
      const significant = digits.replace(/0+$/, "");
      return (mantissa.startsWith("-") ? "-" : "") + significant + "e" +
        (Number(exponent) - fraction.length + digits.length - significant.length);
    };
    n.oninput = () => {
      const parsed = Number(n.value);
      n.setCustomValidity(n.value && (Math.abs(parsed) > Number.MAX_SAFE_INTEGER ||
        normalized(n.value) !== normalized(String(parsed)))
        ? "This number exceeds the portable numeric range or precision." : "");
    };
  }
  n.onchange = () => {
    if (type === "number") n.oninput();
    if (!n.reportValidity()) return;
    set(
      multiple
        ? [...n.selectedOptions].map((o) => o.value)
        : type === "checkbox"
          ? n.checked
          : type === "number" && n.value !== ""
            ? Number(n.value)
            : n.value,
    );
  };
  return n;
}
export function schemaFields(parent, node, redraw, fixedObject = false) {
  const area = el("div", null, { class: "schema-fields" });
  parent.append(area);
  if (!fixedObject) field(
    area,
    "Type",
    node.type,
    (v) => {
      for (const k of Object.keys(node)) delete node[k];
      node.type = v;
      if (v === "object") node.properties = {};
      if (v === "array") node.items = { type: "string" };
      redraw();
    },
    { options: ["string", "number", "boolean", "object", "array"] },
  );
  if (node.type === "array") {
    schemaFields(area, node.items, redraw);
    return;
  }
  if (node.type !== "object") return;
  for (const [name, child] of Object.entries(node.properties || {})) {
    const section = group(area, name);
    if (typeof child === "string") {
      field(
        section,
        "Field type",
        child,
        (v) => {
          node.properties[name] = {
            type: v,
            ...(v === "array"
              ? { items: { type: "string" } }
              : v === "object"
                ? { properties: {} }
                : {}),
          };
          redraw();
        },
        { options: ["string", "number", "boolean", "object", "array"] },
      );
    } else schemaFields(section, child, redraw);
    section.append(
      button("Remove field", () => {
        delete node.properties[name];
        redraw();
      }),
    );
  }
  let name = "";
  field(area, "New field name", "", (v) => (name = v));
  area.append(
    button("Add field", () => {
      if (
        !name ||
        ["__proto__", "constructor", "prototype"].includes(name) ||
        Object.hasOwn(node.properties, name)
      )
        throw Error("Enter a unique field name");
      node.properties[name] = { type: "string" };
      redraw();
    }),
  );
}

// The persisted block text remains the interoperable JSON document or upstream binding.
export function toolInputs(panel, schema, row, refs, changed, inspect, bindings = true, bindingLabel = ref => ref) {
  let data;
  try { data = JSON.parse(row.text || "{}"); } catch { data = null; }
  const literal = data && typeof data === "object" && !Array.isArray(data);
  if (bindings) field(panel, "Input source", literal ? "fields" : "binding", mode => {
    row.text = mode === "fields" ? "{}" : "{{input}}";
    changed();
    inspect();
  }, { options: [["Input fields", "fields"], ["Workflow value", "binding"]] });
  function binding(parent, name, value, save) {
    field(parent, name + " binding", value, save, { list: refs });
    if (!bindings) return;
    field(parent, "Bind " + name + " to", refs.includes(value) ? value : "", ref => {
      if (ref) { save(ref); inspect(); }
    }, { options: [["Select a workflow value", ""], ...refs.map(ref => [bindingLabel(ref), ref])] });
  }
  if (!literal) {
    binding(panel, "Workflow value", row.text, v => { row.text = v; changed(); });
    return;
  }
  function edit(parent, name, spec, value, save) {
    if (bindings) {
      const bound = typeof value === "string" && /^\{\{[^{}]+\}\}$/.test(value);
      if (bound) {
        binding(parent, name, value, save);
        parent.append(button("Use literal for " + name, () => { save(undefined); inspect(); }));
        return;
      }
      parent.append(button("Bind " + name, () => { save("{{input}}"); inspect(); }));
    }
    if (spec.type === "object") {
      const section = group(parent, name);
      section.open = true;
      for (const [key, prop] of Object.entries(spec.properties || {}))
        edit(section, key, prop, value?.[key], v => { value = { ...value, [key]: v }; save(value); });
    } else if (spec.type === "array") {
      const section = group(parent, name);
      section.open = true;
      const items = Array.isArray(value) ? value.slice() : [];
      items.forEach((v, i) => {
        edit(section, name + " " + (i + 1), spec.items, v, next => { items[i] = next; save(items); });
        section.append(button("Remove item " + (i + 1), () => { items.splice(i, 1); save(items); inspect(); }));
      });
      section.append(button("Add item", () => {
        if (items.length >= (spec.maxItems || 64)) return;
        items.push({ number: 0, string: "", boolean: false, object: {}, array: [] }[spec.items.type]);
        save(items);
        inspect();
      }));
    } else if (spec.type === "boolean") {
      field(parent, name, value == null ? "" : String(value), v => save(v === "true"),
        { options: [["Choose", ""], "true", "false"] });
    } else {
      const input = field(parent, name, value, save, spec.type === "number" ? { type: "number" } : { list: refs });
      if (spec.type === "number") input.step = "any";
    }
  }
  for (const [name, spec] of Object.entries(schema.properties || {}))
    edit(panel, name, spec, data[name], v => {
      data = { ...data, [name]: v };
      row.text = JSON.stringify(data);
      changed();
    });
}
export async function rpc(base, action, args = {}) {
  const r = await fetch(base + "/editor/" + action, {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      "X-CSRF-Token": document.querySelector("meta[name=csrf-token]").content,
    },
    body: JSON.stringify(args),
  });
  if (!r.ok) throw Error(await r.text());
  return r.json();
}
export function canvas(
  container,
  graph,
  positions,
  onSelect,
  onRoute,
  onMove,
  states = {},
  onRemove = () => {},
) {
  const df = new Drawflow(container);
  df.reroute = false;
  df.start();
  const ids = new Map(),
    reverse = new Map();
  let painting = true;
  const traversal = [],
    pending = [graph.document.start],
    seen = new Set();
  while (pending.length) {
    const id = pending.shift(),
      r = graph.row(id);
    if (!r || seen.has(id)) continue;
    seen.add(id);
    traversal.push(id);
    pending.push(...r.routes.map((x) => x.to));
  }
  for (const r of graph.document.rows)
    if (!seen.has(r.id)) traversal.push(r.id);
  graph.document.rows.forEach((r) => {
    const card = el("div");
    card.append(
      el("span", (r.id === graph.document.start ? "Entry · " : "") + activityLabel(r.kind), {
        class: "node-type",
      }),
      el("span", r.title, { class: "node-label" }),
    );
    if (r.provider && r.model)
      card.append(el("small", r.provider + " / " + r.model));
    else if (r.kind === "Call workflow" && r.tools?.length)
      card.append(el("small", r.tools[0].split("@")[0]));
    if (states[r.id])
      card.append(el("span", states[r.id], { class: "node-type" }));
    for (const x of r.routes)
      card.append(
        el(
          "span",
          x.label +
            (x.to === "$finish" ? " → Finish" : !x.to ? " · Unconnected" : ""),
          { class: "route-label" },
        ),
      );
    const i = traversal.indexOf(r.id);
    const saved = positions?.[r.id];
    const pos =
      Array.isArray(saved) && saved.length === 2 && saved.every(Number.isFinite)
        ? saved
        : [35 + (i % 3) * 225, 65 + Math.floor(i / 3) * 175 + (i % 2) * 48];
    const nid = df.addNode(
      "activity",
      1,
      r.routes.length,
      ...pos,
      "activity",
      {},
      card.outerHTML,
    );
    ids.set(r.id, nid);
    reverse.set(String(nid), r.id);
    const node = container.querySelector("#node-" + nid);
    node.dataset.row = r.id;
    node.tabIndex = 0;
    node.setAttribute("role", "button");
    node.setAttribute("aria-label", activityLabel(r.kind) + " · " + r.title);
    node.onkeydown = (e) => {
      if (e.key === "Enter") onSelect(r.id);
    };
  });
  for (const route of graph.routes())
    if (ids.has(route.destination))
      df.addConnection(
        ids.get(route.source),
        ids.get(route.destination),
        "output_" + route.port,
        "input_1",
      );
  painting = false;
  df.on("nodeRemoved", (nid) => onRemove(reverse.get(String(nid))));
  df.on("nodeSelected", (id) => onSelect(reverse.get(String(id))));
  df.on("nodeMoved", (id) => {
    const n = df.getNodeFromId(id);
    onMove(reverse.get(String(id)), [n.pos_x, n.pos_y]);
  });
  for (const [event, remove] of [
    ["connectionCreated", false],
    ["connectionRemoved", true],
  ])
    df.on(event, (c) => {
      if (painting) return;
      const row = reverse.get(String(c.output_id)),
        port = Number(c.output_class.slice(7)),
        target = reverse.get(String(c.input_id));
      if (remove && graph.row(row)?.routes[port - 1]?.to !== target) return;
      onRoute(row, port, remove ? null : target);
    });
  return df;
}
export async function editor(root, base) {
  const catalog = await rpc(base, "list");
  const descriptors = catalog.blocks;
  const bar = document.querySelector("#toolbar"),
    palette = document.querySelector("#palette"),
    panel = document.querySelector("#inspect");
  let surface = document.querySelector("#canvas"),
    graph,
    record = {},
    revision = 0,
    selected,
    dirty = false,
    generation = 0,
    df,
    positions = {},
    saving = null;
  const id = root.dataset.id;
  const load = async () => {
    record = await rpc(base, "get", { id });
    revision = record.draft?.revision ?? 0;
    const design = record.draft?.design ?? record.design;
    if (!design) {
      feedback("Native workflow · No editable projection is available.");
      panel.append(el("pre", record.legacyDefinition));
      return false;
    }
    graph = new Graph(design, descriptors);
    return true;
  };
  const supported = Object.keys(templates).filter((k) =>
    (!k.startsWith("Typed ") || catalog.dataVersion === 2) && templates[k].every(([kind]) => descriptors.some((d) => d.kind === kind)),
  );
  if (!id) {
    feedback(
      "Choose a starting point. All templates create ordinary editable drafts.",
    );
    let name = "",
      title = "",
      choice = supported.includes("Human approval")
        ? "Human approval"
        : supported[0],
      provider = catalog.providers?.[0]?.id || "",
      model = "";
    const f = el("div", null, { class: "panelbox" });
    root.replaceChildren(f);
    f.append(el("h2", "New workflow"));
    field(f, "Workflow ID", "", (v) => (name = v));
    field(f, "Title", "", (v) => (title = v));
    let ai;
    field(
      f,
      "Template",
      choice,
      (v) => {
        choice = v;
        ai.hidden = !needsAI();
      },
      { options: supported },
    );
    const needsAI = () =>
      templates[choice].some(([k]) => k === "Agent" || k === "Inference");
    ai = el("section");
    f.append(ai);
    ai.hidden = !needsAI();
    field(ai, "Provider connection", provider, (v) => (provider = v), {
      options: (catalog.providers || []).map((p) => p.id),
    });
    const pick = field(ai, "Model identifier", model, (v) => (model = v), {
      list: [],
    });
    const available = el("p");
    ai.append(
      button("Discover models", async () => {
        try {
          const found = await rpc(base, "models", { provider });
          const dl = document.getElementById(pick.getAttribute("list"));
          dl.replaceChildren(
            ...(found.models || []).map((m) =>
              el("option", null, { value: m.id }),
            ),
          );
          available.textContent =
            found.status +
            " · " +
            (found.models || []).length +
            " models. Select or enter a model identifier.";
        } catch (e) {
          available.textContent = e.message;
        }
      }),
      available,
    );
    const notice = el("p");
    if (catalog.dataVersion === 2) {
      const file = el("input", null, {type:"file",accept:".json,application/json"});
      file.hidden = true;
      file.onchange = async () => {
        try {
          const source = file.files[0];
          if (!source) return;
          if (source.size > 32000) throw Error("Draft exceeds the 32,000-byte design limit.");
          const design = JSON.parse(await source.text());
          if (!/^[a-zA-Z0-9_-]{1,64}$/.test(design.id)) throw Error("Invalid workflow ID.");
          await rpc(base, "save", {id:design.id,revision:0,published:null,dataVersion:2,design});
          location.assign(base + "/workflows?id=" + encodeURIComponent(design.id));
        } catch (e) {notice.textContent=e.message;file.value="";}
      };
      f.append(file, button("Import draft", () => file.click()));
    }
    f.append(
      button("Create draft", async () => {
        try {
          if (!/^[a-zA-Z0-9_-]{1,64}$/.test(name))
            throw Error(
              "Use a workflow ID of 1–64 letters, digits, underscores or hyphens.",
            );
          if (needsAI() && (!provider || !model))
            throw Error("Choose a provider and enter a model.");
          const g = fromTemplate(
            choice,
            name,
            title || name,
            descriptors,
            provider,
            model,
          );
          await rpc(base, "save", {
            id: name,
            revision: 0,
            published: null,
            design: g.document,
          });
          location.assign(base + "/workflows?id=" + encodeURIComponent(name));
        } catch (e) {
          notice.textContent = e.message;
        }
      }),
      notice,
    );
    return;
  }
  if (!(await load())) return;
  const layoutKey = "xin-layout:" + base + ":" + id;
  try {
    positions = JSON.parse(localStorage.getItem(layoutKey)) || {};
  } catch {}
  function changed() {
    generation++;
    dirty = true;
    feedback("Unsaved changes");
  }
  function paint() {
    const fresh = surface.cloneNode(false);
    surface.replaceWith(fresh);
    surface = fresh;
    df = canvas(
      surface,
      graph,
      positions,
      select,
      (row, port, to) => {
        graph.route(row, port, to);
        changed();
        queueMicrotask(() => {
          paint();
          inspect();
        });
      },
      (id, pos) => {
        positions[id] = pos;
        try {
          localStorage.setItem(layoutKey, JSON.stringify(positions));
        } catch {}
      },
      {},
      (id) => {
        graph.remove(id);
        changed();
        queueMicrotask(() => {
          paint();
          select(null);
        });
      },
    );
  }
  function select(id) {
    selected = id;
    for (const n of surface.querySelectorAll(".drawflow-node"))
      n.setAttribute("aria-pressed", String(n.dataset.row === id));
    inspect();
  }
  const arg = () => ({ id, revision, published: record.published ?? null });
  async function save() {
    const invalid = root.querySelector(
      "input:invalid,textarea:invalid,select:invalid",
    );
    if (invalid) {
      invalid.reportValidity();
      throw Error("Correct the highlighted property before saving.");
    }
    if (!dirty && revision) return;
    if (saving) return saving;
    saving = persistDraft();
    try {
      await saving;
    } finally {
      saving = null;
    }
  }
  async function persistDraft() {
    const submitted = generation;
    const saved = await rpc(base, "save", {
      ...arg(),
      ...(catalog.dataVersion ? {dataVersion: catalog.dataVersion} : {}),
      design: graph.document,
    });
    revision = saved.revision;
    dirty = generation !== submitted;
    feedback(
      dirty
        ? "Earlier edits saved · newer changes are unsaved"
        : "Draft saved · revision " + revision,
    );
  }
  async function review(action) {
    await save();
    if (dirty)
      throw Error(
        "The draft changed during saving. Review your changes and try again.",
      );
    const validated = arg();
    const check = await rpc(base, "check", validated);
    if (dirty || revision !== validated.revision)
      throw Error("The draft changed during validation. Validate again.");
    for (const node of surface.querySelectorAll(".drawflow-node"))
      node.removeAttribute("aria-invalid");
    if (check.errors.length) {
      const messages = document.querySelector("#feedback");
      messages.replaceChildren();
      for (const issue of check.errors) {
        const id = issue.split(" · ")[0];
        const node = [...surface.querySelectorAll(".drawflow-node")].find(
          (n) => n.dataset.row === id,
        );
        if (node) {
          node.setAttribute("aria-invalid", "true");
          messages.append(
            button(issue, () => {
              select(id);
              node.focus();
            }),
          );
        } else messages.append(el("p", issue));
      }
      const invalid = check.errors[0].split(" · ")[0];
      if (graph.row(invalid)) select(invalid);
      return;
    }
    feedback("Validated · revision " + revision);
    if (action === "check") return;
    if (
      !confirm(
        action === "publish"
          ? "Publish this immutable revision? Existing sessions keep their pinned revision."
          : "Start a draft test session? Running it may use paid inference, tools or external services.",
      )
    )
      return;
    const result = await rpc(base, action, validated);
    if (action === "try")
      location.assign(
        base + "/sessions?id=" + encodeURIComponent(result.sessionId),
      );
    else {
      if (dirty) {
        record = await rpc(base, "get", { id });
        revision = record.draft?.revision ?? 0;
        feedback("Published earlier edits · newer changes are unsaved");
      } else {
        await load();
        feedback("Published · existing sessions retain their revision");
      }
      toolbar();
      paint();
      select(selected);
    }
  }
  const typedEditor = () => dataEditor({field, group, button, el, rpc, base, catalog, graph, changed});
  function types() {
    panel.replaceChildren(el("h2","Workflow and global types"));
    typedEditor().types(panel,types);
  }
  function toolbar() {
    document.querySelector(".heading h1").textContent = graph.document.title;
    bar.replaceChildren();
    field(bar, "Workflow title", graph.document.title, (v) => {
      graph.document.title = v;
      changed();
    });
    const publish = button("Publish", () => review("publish"));
    publish.classList.add("primary");
    bar.append(
      button("Save draft", save),
      button("Validate", () => review("check")),
      button("Test", () => review("try")),
      publish,
      ...(graph.descriptors.has("Set variable") ? [button("Variables", variables)] : []),
      ...(catalog.dataVersion ? [button("Types",types)] : []),
      button("Contract", contract),
      button("History", history),
    );
  }
  const scopeOptions = [["Run", "run"], ["Session", "session"]];
  const variableBinding = (row) => "{{vars." + (row.variableScope === "session" ? "session." : "") + row.variable + "}}";
  function variables() {
    panel.replaceChildren(el("h2", "Workflow variables"));
    if (graph.document.data) return typedEditor().variables(panel,variables);
    const assignments = graph.document.rows.filter((row) => row.kind === "Set variable");
    const scoped = graph.descriptors.get("Set variable").fields.includes("variableScope");
    const bindings = new Map(assignments.filter(row => row.variable).map(row => [variableBinding(row), row]));
    for (const [binding, assignment] of bindings) {
      const key = assignment.variable;
      const section = group(panel, scoped ? key + (assignment.variableScope === "session" ? " · Session" : " · Run") : key);
      section.append(button("Add increment block", () => {
        const row = graph.add("Set variable");
        if (assignment.variableScope === "session") row.variableScope = "session";
        Object.assign(row, { title: "Increment " + key, variable: key, op: "add", text: "1" });
        changed();
        paint();
        select(row.id);
        feedback("Connect this block where " + key + " should increase.");
      }));
      for (const row of assignments.filter((row) => variableBinding(row) === binding))
        section.append(button("Edit " + row.title, () => select(row.id)));
    }
    for (const row of assignments.filter((row) => !row.variable))
      panel.append(button(row.title, () => select(row.id)));
    panel.append(el("p", "Select a variable above to edit an assignment or add an increment. Connect each block where its change should take effect."));
    const name = field(panel, "New variable name", "", () => {});
    name.maxLength = 64;
    let scope = "run";
    if (scoped) field(panel, "Scope", scope, v => { scope = v; }, { options: scopeOptions });
    const value = field(panel, "Initial value", "", () => {}, { type: "long" });
    panel.append(button("Add variable", () => {
      const key = name.value.trim();
      if (!/^[A-Za-z0-9_-]{1,64}$/.test(key))
        throw Error("Use 1–64 letters, digits, underscores or hyphens for the variable name.");
      if (assignments.some((row) => row.variable === key && (row.variableScope || "run") === scope))
        throw Error("This variable already exists. Select its assignment above to edit it.");
      const row = graph.add("Set variable");
      if (scope === "session") row.variableScope = "session";
      Object.assign(row, { title: "Set " + key, variable: key, text: value.value });
      changed();
      paint();
      select(row.id);
      feedback(graph.document.start === row.id
        ? "Variable added as the entry block. Choose its next destination."
        : "Variable block added. Connect an upstream outcome to it and choose its next destination.");
    }));
  }
  function history() {
    panel.replaceChildren(el("h2", "Revision history"));
    for (const v of record.history || [])
      panel.append(
        button(v.slice(0, 16), async () => {
          const snap = await rpc(base, "revision", { id, version: v });
          const details = el("div");
          details.append(
            el("h3", snap.design?.title || "Native revision"),
            el("code", v),
          );
          for (const r of snap.design?.rows || [])
            details.append(el("p", r.title + " · " + r.kind));
          const body = group(details, "Revision details");
          body.append(
            el(
              "pre",
              snap.design
                ? JSON.stringify(snap.design, null, 2)
                : snap.native || "No projection available",
            ),
          );
          if (snap.design)
            details.append(
              button("Restore as draft", async () => {
                if (confirm("Replace the editable draft with this revision?")) {
                  if (saving) await saving;
                  graph = new Graph(snap.design, descriptors);
                  selected = null;
                  changed();
                  await save();
                  paint();
                  toolbar();
                  select(graph.document.start);
                }
              }),
            );
          panel.append(details);
        }),
      );
    if (!record.history?.length)
      panel.append(el("p", "No published revisions."));
  }
  function contract() {
    panel.replaceChildren(el("h2", "Callable contract"));
    const doc = graph.document;
    if (doc.data) typedEditor().schema(panel,"Workflow result type",doc.data.result,v=>{doc.data.result=v;changed();},contract);
    field(
      panel,
      "Expose as callable workflow",
      !!doc.callable,
      (v) => {
        if (v)
          doc.callable = {
            description: "",
            input: doc.data ? {type:"schema",contract:{type:"string"}} : {type:"string"},
            output: doc.data ? {type:"schema",contract:structuredClone(doc.data.result)} : {type:"string"},
            grants: [],
          };
        else delete doc.callable;
        changed();
        contract();
      },
      { type: "checkbox" },
    );
    const c = doc.callable;
    if (!c) return;
    field(panel, "Description", c.description, (v) => {
      c.description = v;
      changed();
    });
    for (const k of ["input", "output"]) {
      panel.append(
        el("h3", k === "input" ? "Input parameters" : "Output fields"),
      );
      if (c[k].type === "schema") typedEditor().schema(panel,k+" type",c[k].contract,v=>{c[k].contract=v;changed();},contract);
      else schemaFields(panel, c[k], () => { changed(); contract(); });
    }
    field(
      panel,
      "Child resources",
      c.grants,
      (v) => {
        c.grants = v;
        changed();
      },
      { options: catalog.resources, multiple: true },
    );
  }
  function inspect() {
    panel.replaceChildren();
    const r = graph.row(selected);
    if (!r) {
      panel.append(
        el("h2", "Activity properties"),
        el("p", "Select a block on the canvas or add one from the palette."),
      );
      return;
    }
    const d = graph.descriptors.get(r.kind);
    panel.append(el("small", activityLabel(r.kind)), el("h2", r.title));
    const set = (k, v) => {
      if (v === "") delete r[k];
      else r[k] = v;
      changed();
    };
    field(panel, "Activity title", r.title, (v) => {
      r.title = v;
      changed();
      paint();
    });
    const toolResources = catalog.toolDescriptors || [];
    function selectedTool(row) {
      const key = graph.descriptors.get(row.kind)?.configuration?.find(f => f.resourceType === "tool")?.name;
      return key && toolResources.find(item => item.id === row.configuration?.[key]);
    }
    const refs = [
      "{{input}}",
      ...graph.document.rows.flatMap((x) => [
        "{{" + x.id + ".result}}",
        ...Object.keys(selectedTool(x)?.capabilities?.outputSchema?.properties || x.schema || {}).map((k) => "{{" + x.id + "." + k + "}}"),
        ...(x.variable ? [variableBinding(x)] : []),
      ]),
    ];
    const fields = d?.fields || [];
    const typed = !!graph.document.data;
    const variables = graph.document.data?.variables || [];
    const selectedVariable = () => variables.find(v=>v.name===r.variable && v.scope===(r.variableScope || "run"));
    function sourceSchema(source) {
      const parts=(source || "").split(".");
      const session=parts[1]==="session";
      const activity=graph.row(parts[0]);
      let schema=parts[0]==="vars" ? variables.find(v=>v.name===parts[session?2:1] && v.scope===(session?"session":"run"))?.schema :
        parts[0]==="input" ? graph.document.callable?.input?.contract :
        selectedTool(activity || {})?.capabilities.outputSchema || activity?.responseSchema || graph.descriptors.get(activity?.kind)?.outputSchema ||
        (activity?.kind==="Set variable" ? variables.find(v=>v.name===activity.variable)?.schema :
        {type:["Condition","Confirmation"].includes(activity?.kind)?"boolean":"string"});
      for (const key of parts.slice(parts[0]==="vars"?(session?3:2):1)) schema=typedEditor().resolve(schema)?.properties?.[key];
      return schema || {type:"string"};
    }
    if (typed && fields.includes("variable")) {
      field(panel,"Variable",r.variable || "",v=>{
        r.variable=v;r.variableScope=variables.find(x=>x.name===v)?.scope;changed();inspect();
      },{options:[["Select a variable",""],...variables.map(v=>v.name)]});
      const schema=selectedVariable()?.schema;
      field(panel,"Operation",r.op,v=>{set("op",v);inspect();},{options:["integer","number"].includes(typedEditor().resolve(schema).type)?["set","add"]:["set"]});
      if (schema) typedEditor().binding(panel,"Operand",schema,r.value,v=>set("value",v),r,inspect);
    }
    if (!typed && fields.includes("variable")) {
      if (fields.includes("variableScope")) {
        field(panel, "Scope", r.variableScope || "run", v => {
          set("variableScope", v === "session" ? v : "");
          inspect();
        }, { options: scopeOptions });
        if (r.variableScope === "session")
          panel.append(el("p", "A successful turn saves this value for the next turn in this session. Set value replaces it each time the block runs."));
      }
      field(panel, "Variable name", r.variable, (v) => set("variable", v), {
        list: [...new Set(graph.document.rows.map((row) => row.variable).filter(Boolean))],
      });
      field(panel, "Operation", r.op, (v) => {
        set("op", v);
        inspect();
      }, { options: [["Set value", "set"], ["Add to current value", "add"]] });
      if (r.op === "add")
        panel.append(el("p", "Enter 1 to increment by one each time this block runs. An unset variable starts at zero."));
    }
    const toolField = d?.configuration?.find(f => f.resourceType === "tool");
    if (toolField) {
      const selector = field(panel, "Tool", r.configuration?.[toolField.name], v => {
        const previous = r.configuration?.[toolField.name];
        const hasFields = !typed && r.text?.trimStart().startsWith("{") && !r.text.trimStart().startsWith("{{") && r.text.trim() !== "{}";
        if (previous && hasFields && !confirm("Changing tools clears the current input fields. Continue?")) {
          selector.value = previous;
          return;
        }
        if (!typed && (!r.text || (previous && hasFields))) r.text = "{}";
        if (typed) delete r.toolContract;
        r.configuration = { ...r.configuration, [toolField.name]: v };
        changed();
        paint();
        inspect();
      }, { options: [["Choose a tool", ""], ...toolResources.map(t => [t.type === "workflow" ? t.id : t.capabilities?.name || t.id, t.id])] });
      const tool = selectedTool(r);
      if (tool) {
        panel.append(el("p", tool.description), el("h3", "Tool inputs"));
        const available = [...new Set(refs)].filter(ref => !ref.startsWith("{{" + r.id + "."));
        if (typed) typedEditor().binding(panel,"Tool arguments",tool.capabilities.inputSchema,r.value,v=>set("value",v),r,inspect);
        else toolInputs(panel, tool.capabilities.inputSchema, r, available, changed, inspect, true, ref => {
          if (ref === "{{input}}") return "Incoming value";
          const source = graph.row(ref.slice(2).split(".")[0]);
          return source ? source.title + " · " + ref : ref;
        });
      } else if (!toolResources.length) {
        panel.append(el("p", "No tools are available to this connection. Check tool registration and grants in Resources."));
      }
    }
    if (typed && d.human)
      typedEditor().binding(panel,"Question",{type:"string"},r.value || {kind:"template",value:r.text},
        v=>{r.text="";set("value",v);},r,inspect);
    if (typed && r.kind==="Condition") {
      const schema=sourceSchema(r.value?.source);
      typedEditor().binding(panel,"Left operand",schema,r.value,v=>set("value",v),r,inspect,false,true);
      if(r.value?.source) {
        const controls=el("div");
        panel.append(controls);
        rpc(base,"contracts",{design:graph.document,activity:r.id}).then(contract=>{
          if(!controls.isConnected) return;
          field(controls,"Operation",r.op,v=>{set("op",v);if (["isNull","isNotNull"].includes(v)) delete r.right;inspect();},{options:contract.operators || []});
          if(contract.input && !["isNull","isNotNull"].includes(r.op))
            typedEditor().binding(controls,"Right operand",contract.input,r.right,v=>set("right",v),r,inspect);
        }).catch(error=>controls.append(el("p",error.message)));
      }
    }
    if (typed && d.inputSchema) typedEditor().binding(panel,"Activity input",d.inputSchema,r.value,v=>set("value",v),r,inspect);
    if (typed && fields.includes("model")) {
      const settings = group(panel,"Dynamic inference settings");
      rpc(base,"contracts",{design:graph.document,activity:r.id}).then(contract=>{
        if (!settings.isConnected) return;
        for (const [key,schema] of Object.entries(contract.inferenceSettings || {})) {
          if (r.inferenceSettings?.[key]) {
            settings.append(button("Use configured "+key,()=>{delete r.inferenceSettings[key];changed();inspect();}));
            typedEditor().binding(settings,key,schema,r.inferenceSettings[key],v=>{r.inferenceSettings[key]=v;changed();},r,inspect);
          } else settings.append(button("Bind "+key,()=>{(r.inferenceSettings ||= {})[key]={kind:"reference",source:""};changed();inspect();}));
        }
      }).catch(error=>settings.append(el("p",error.message)));
    }
    if (typed && fields.includes("model"))
      typedEditor().binding(panel,"Prompt",{type:"string"},r.value,v=>set("value",v),r,inspect);
    if (typed && r.kind==="Call workflow" && r.tools?.length) {
      const input=catalog.callables[r.tools[0]]?.input;
      if (input) typedEditor().binding(panel,"Workflow input",input.contract || input,r.value,v=>set("value",v),r,inspect);
    }
    if (!typed && fields.includes("text") && !toolField) {
      const combine = r.kind === "Coalesce";
      if (combine)
        panel.append(el("p", "Insert named outputs or variables in the order you want them to appear. Include any labels and spacing in the combined text."));
      const t = field(
        panel,
        fields.includes("variable") ? (r.op === "add" ? "Amount to add" : "New value") : combine ? "Combined output" : "Prompt or value",
        r.text,
        (v) => {
          r.text = v;
          changed();
        },
        { type: "long" },
      );
      field(
        panel,
        "Insert binding",
        "",
        (v) => {
          if (v) {
            r.text = t.value + v;
            t.value = r.text;
            changed();
          }
        },
        { options: [["Choose a binding", ""], ...(combine
          ? [...new Set(refs)].filter(ref => ref !== "{{input}}" && !ref.startsWith("{{" + r.id + ".")).map(ref => {
              const source = graph.row(ref.slice(2).split(".")[0]);
              return source ? [source.title + " · " + ref, ref] : ref;
            })
          : refs)] },
      );
    }
    if (!typed && fields.includes("op") && !fields.includes("variable"))
      field(panel,"Operation",r.op,v=>set("op",v),{options:["equals","greater","atLeast"]});
    if (!typed && fields.includes("operand"))
      field(panel, "operand", r.operand, (v) => set("operand", v), { list: refs });
    if (fields.includes("model")) {
      field(
        panel,
        "Provider connection",
        r.provider,
        (v) => {
          set("provider", v);
          inspect();
        },
        { list: [...(catalog.providers || []).map((p) => p.id), ...(typed?[]:refs)] },
      );
      const input = field(
        panel,
        "Model identifier",
        r.model,
        (v) => set("model", v),
        { list: typed?[]:refs },
      );
      const status = el("p", "Model capabilities unknown until reported.");
      panel.append(
        button("Discover models", async () => {
          const result = await rpc(base, "models", { provider: r.provider });
          const dl = document.getElementById(input.getAttribute("list"));
          for (const m of result.models || [])
            dl.append(el("option", null, { value: m.id }));
          status.textContent =
            result.status +
            " · " +
            (result.models || [])
              .map(
                (m) =>
                  m.id +
                  " (tools: " +
                  (m.capabilities?.toolCalling ?? "unknown") +
                  ", structured: " +
                  (m.capabilities?.structuredOutput ?? "unknown") +
                  ")",
              )
              .join(", ");
        }),
        status,
      );
      const advanced = group(panel, "Inference settings");
      if (catalog.assistantPreviews)
        field(advanced, "Show live response", r.streamResponse, v => set("streamResponse", v), { type: "checkbox" });
      const options = group(advanced, "Provider-specific options");
      const raw = el("textarea", null, {
        "aria-label": "Provider options JSON",
      });
      raw.value = JSON.stringify(r.providerOptions || {}, null, 2);
      options.append(
        raw,
        button("Apply provider options", () => {
          const parsed = JSON.parse(raw.value);
          if (!parsed || Array.isArray(parsed) || typeof parsed !== "object")
            throw Error("Enter an object of supported provider options.");
          set("providerOptions", parsed);
        }),
      );
      for (const [k, n, min, max] of [
        ["maxOutputTokens", "Maximum output tokens", 1, 16384],
        ["contextBytes", "Serialized context limit (bytes)", 256, 65536],
        ["temperature", "Temperature", 0, 2],
      ]) {
        const input = field(advanced, n, r[k], (v) => set(k, v), {
          type: "number",
          min,
          max,
        });
        if (k === "temperature") input.step = "any";
      }
      if (
        catalog.providers?.find((p) => p.id === r.provider)?.capabilities
          ?.supportsReasoning !== false ||
        r.reasoningEffort
      )
        field(
          advanced,
          "Reasoning effort",
          r.reasoningEffort,
          (v) => set("reasoningEffort", v),
          { list: ["low", "medium", "high", ...refs] },
        );
      field(advanced, "Skills", r.skills || [], (v) => set("skills", v), {
        options: catalog.resources
          .filter((k) => k.startsWith("skill/"))
          .map((k) => k.slice(6)),
        multiple: true,
      });
    }
    if (fields.includes("memory"))
      field(
        panel,
        "Conversation history",
        r.history,
        (v) => set("history", v),
        { type: "checkbox" },
      );
    if (fields.includes("tools")) {
      const callable = r.kind === "Call workflow" || r.kind === "Inference";
      field(
        panel,
        "Tools and callable revisions",
        r.tools || [],
        (v) => {
          if (typed) {
            delete r.toolRevisions;
            if (r.boundArguments && r.tools?.length === 1) {
              r.toolArguments = { [r.tools[0]]: r.boundArguments };
              delete r.boundArguments;
            }
            for (const key of Object.keys(r.toolArguments || {}))
              if (!v.includes(key)) delete r.toolArguments[key];
          }
          set("tools", v);
          inspect();
        },
        {
          options: catalog.tools.filter(
            (t) => !callable || t.startsWith("workflow:"),
          ),
          multiple: true,
        },
      );
      for (const key of r.tools || []) {
        const c = catalog.callables?.[key];
        if (c) {
          const summary = group(panel, c.name + " · " + c.version.slice(0, 8));
          summary.append(
            el("p", c.description),
            el("p", "Resources: " + (c.grants || []).join(", ")),
            el(
              "pre",
              JSON.stringify({ input: c.input, output: c.output }, null, 2),
            ),
          );
        }
      }
    }
    if (typed && (fields.includes("model") || r.kind === "Text input")) {
      field(panel,"Structured response",!!r.responseSchema,on=>{
        if (on) r.responseSchema={type:"object",properties:{},required:[],additionalProperties:false};else delete r.responseSchema;
        changed();inspect();
      },{type:"checkbox"});
      if (r.responseSchema) typedEditor().schema(panel,"Response type",r.responseSchema,v=>set("responseSchema",v),inspect);
    }
    if (!typed && fields.includes("schema")) {
      const s = group(panel, "Structured output");
      for (const [k, v] of Object.entries(r.schema || {})) {
        s.append(
          el("p", k + " · " + v),
          button("Remove " + k, () => {
            delete r.schema[k];
            changed();
            inspect();
          }),
        );
      }
      let k = "",
        type = "string";
      field(s, "Field name", "", (v) => (k = v));
      field(s, "Field type", type, (v) => (type = v), {
        options: ["string", "number", "boolean"],
      });
      s.append(
        button("Add result field", () => {
          if (!k || k === "__proto__") return;
          r.schema = { ...r.schema, [k]: type };
          changed();
          inspect();
        }),
      );
    }
    for (const f of d?.configuration || []) {
      if (f === toolField) continue;
      field(
        panel,
        f.label || f.name,
        r.configuration?.[f.name] ?? f.default,
        (v) => {
          r.configuration = { ...r.configuration, [f.name]: v };
          changed();
        },
        {
          type:
            { Boolean: "checkbox", Int32: "number", Float: "number" }[f.type] ||
            "text",
          min: f.minimum,
          max: f.maximum,
          options: f.options,
        },
      );
    }
    if (typed && fields.includes("model")) {
      for (const tool of r.tools || []) {
        const callable = catalog.callables?.[tool];
        const input = callable?.inputSchema || callable?.input?.contract || callable?.input;
        if (input?.type !== "object" || !input.properties || input.enum) continue;
        const box = group(panel, callable.name + " · argument ownership");
        const bound = r.boundArguments || r.toolArguments?.[tool] || {};
        for (const [key, property] of Object.entries(input.properties)) {
          const schema = typeof property === "string" ? {type: property} : property;
          field(box, "Workflow supplies " + key, Object.hasOwn(bound, key), use => {
            if (use) bound[key] = {kind: "reference", source: ""};
            else delete bound[key];
            (r.toolArguments ||= {})[tool] = bound;
            delete r.boundArguments;
            changed();
            inspect();
          }, {type: "checkbox"});
          if (bound[key]) typedEditor().binding(box, key, schema, bound[key], value => {
            bound[key] = value;
            changed();
          }, r, inspect);
        }
      }
    }
    panel.append(el("h3", "Outcome routes"));
    if (typed && !r.routes.some(x=>x.id==="failed"))
      panel.append(button("Add failure route",()=>{r.routes.push({id:"failed",label:"Failed",to:null});changed();paint();inspect();}));
    for (const [i, x] of r.routes.entries()) {
      const box = group(
        panel,
        x.label +
          " → " +
          (graph.row(x.to)?.title ||
            (x.to === "$finish" ? "Finish" : "Unconnected")),
      );
      if (d?.dynamicExits)
        field(box, "Outcome name", x.label, (v) => {
          x.label = v;
          changed();
          paint();
          inspect();
        });
      field(
        box,
        "Destination",
        x.to || "",
        (v) => {
          graph.route(r.id, i + 1, v || null);
          changed();
          paint();
          inspect();
        },
        {
          options: [
            ["Unconnected", ""],
            ["Finish", "$finish"],
            ...graph.document.rows.map((n) => [n.title, n.id]),
          ],
        },
      );
      if (typed && x.to==="$finish") {
        field(box,"Return activity output",!x.return,use=>{
          if (use) delete x.return; else x.return={kind:"reference",source:r.id};
          changed();inspect();
        },{type:"checkbox"});
        if (x.return) typedEditor().binding(box,"Return",graph.document.data.result,x.return,v=>{x.return=v;changed();},r,inspect,x.id);
      }
      if (!typed) field(
        box,
        "Route value",
        x.value,
        (v) => {
          x.value = v;
          changed();
        },
        { list: refs },
      );
      field(
        box,
        "Inherit resources",
        x.grants == null,
        (v) => {
          if (v) delete x.grants;
          else x.grants = [];
          changed();
          inspect();
        },
        { type: "checkbox" },
      );
      if (x.grants != null)
        field(
          box,
          "Granted resources",
          x.grants,
          (v) => {
            x.grants = v;
            changed();
          },
          { multiple: true, options: catalog.resources },
        );
      if (d?.dynamicExits || x.id==="failed")
        box.append(
          button("Remove outcome", () => {
            r.routes.splice(i, 1);
            changed();
            paint();
            inspect();
          }),
        );
    }
    if (d?.dynamicExits)
      panel.append(
        button("Add outcome", () => {
          r.routes.push({
            id: crypto.randomUUID().slice(0, 8),
            label: "New outcome",
            to: null,
          });
          changed();
          paint();
          inspect();
        }),
      );
    const actions = group(panel, "Block actions");
    actions.append(
      button("Set as entry", () => {
        graph.document.start = r.id;
        changed();
        paint();
      }),
      button("Duplicate block", () => {
        const copy = structuredClone(r);
        copy.id = crypto.randomUUID().slice(0, 8);
        copy.title += " copy";
        graph.document.rows.push(copy);
        changed();
        paint();
        select(copy.id);
      }),
      button("Remove block", () => {
        if (confirm("Remove this block and disconnect incoming routes?")) {
          graph.remove(r.id);
          changed();
          paint();
          select(null);
        }
      }),
    );
  }
  palette.append(el("h2", "Activities"));
  const search = el("input", null, {
    type: "search",
    placeholder: "Find activity",
    "aria-label": "Find activity",
  });
  palette.append(search);
  const category = (d) =>
    d.category || (d.kind === "Xin.InvokeTool" ? "Tools" : "") ||
    (d.human
      ? "Human interaction"
      : d.fields.includes("model")
        ? "Inference"
        : d.configuration?.length
          ? "Module activities"
          : "Workflow");
  let filter = "";
  const filterActivities = () =>
    palette
      .querySelectorAll(".palette-item")
      .forEach(
        (b) =>
          (b.hidden =
            !b.textContent.toLowerCase().includes(search.value.toLowerCase()) ||
            (filter && b.dataset.category !== filter)),
      );
  field(
    palette,
    "Category",
    "",
    (v) => {
      filter = v;
      filterActivities();
    },
    {
      options: [["All activities", ""], ...new Set(descriptors.map(category))],
    },
  );
  for (const d of descriptors) {
    const label = activityLabel(d.kind);
    const b = button(label, () => {
      const r = graph.add(d.kind);
      changed();
      paint();
      select(r.id);
    });
    b.className = "palette-item";
    b.setAttribute("aria-label", label);
    b.dataset.category = category(d);
    b.title =
      d.description ||
      (d.inputs || []).join(", ") + " → " + (d.outputs || []).join(", ");
    palette.append(b);
  }
  search.oninput = filterActivities;
  document.querySelector("#panels").onclick = () => {
    root.querySelector(".studio").classList.toggle("canvas-only");
    for (const node of surface.querySelectorAll(".drawflow-node"))
      df.updateConnectionNodes(node.id);
  };
  document.querySelector("#out").onclick = () => df.zoom_out();
  document.querySelector("#in").onclick = () => df.zoom_in();
  document.querySelector("#reset").onclick = () => {
    paint();
  };
  window.addEventListener("beforeunload", (e) => {
    if (dirty) {
      e.preventDefault();
      e.returnValue = "";
    }
  });
  toolbar();
  paint();
  select(graph.document.start);
  feedback(
    record.draft
      ? record.published &&
        record.draft.basis === record.published &&
        JSON.stringify(record.design) === JSON.stringify(record.draft.design)
        ? "Published · editable draft matches revision"
        : "Saved draft · revision " + revision
      : "Published revision",
  );
}

export async function typeAdministration(panel, base) {
  if (!panel || panel.dataset.loaded) return;
  panel.dataset.loaded = "true";
  const catalog = {types:await rpc(base,"type-list")};
  const controls = dataEditor({field,group,button,el,rpc,base,catalog,graph:{document:{}},changed:()=>{}});
  let draft = {id:"",description:"",schema:{type:"object",properties:{},required:[],additionalProperties:false}};
  const refresh = () => {
    panel.replaceChildren(el("h2","Manage global types"), el("p",null,{role:"status"}));
    field(panel,"Edit revision","",key=>{
      const t=catalog.types.find(t=>t.id+"@"+t.revision===key);
      if (t) { draft={id:t.id,description:t.description,schema:structuredClone(t.schema)};refresh(); }
    },{options:[["Choose a revision",""],...catalog.types.map(t=>t.id+"@"+t.revision)]});
    field(panel,"Type identifier",draft.id,v=>{draft.id=v;});
    field(panel,"Description",draft.description,v=>{draft.description=v;});
    controls.schema(panel,"Schema type",draft.schema,v=>{draft.schema=v;},refresh,true);
    const file=el("input");
    file.type="file";file.accept=".json";file.setAttribute("aria-label","Import definition");
    file.onchange=async()=>{
      if (!file.files.length) return;
      if (file.files[0].size>32768) {file.setCustomValidity("Definition exceeds 32 KiB.");file.reportValidity();return;}
      try {
        const input=JSON.parse(await file.files[0].text());
        await rpc(base,"type-validate",input);draft=input;refresh();
      } catch(error) {file.setCustomValidity(error.message);file.reportValidity();}
    };
    panel.append(file,button("Export definition",()=>{
      const url=URL.createObjectURL(new Blob([JSON.stringify(draft,null,2)],{type:"application/json"}));
      const a=el("a");a.href=url;a.download=(draft.id||"type")+".json";a.click();setTimeout(()=>URL.revokeObjectURL(url),1000);
    }),button("Register revision",async()=>{await rpc(base,"type-register",draft);location.reload();}));
    if (catalog.types.some(t=>t.id===draft.id))
      panel.append(button("Inspect dependencies",async()=>{
        const refs=await rpc(base,"type-dependencies",{id:draft.id});panel.append(el("pre",refs.join("\n") || "No registered dependencies."));
      }));
    if (catalog.types.some(t=>t.id===draft.id && !t.retired))
      panel.append(button("Retire type",async()=>{await rpc(base,"type-retire",{id:draft.id});location.reload();}));
  };
  refresh();
}

export function responseFields(panel) {
  const s=JSON.parse(panel.dataset.valueSchema);
  const input=panel.parentElement.querySelector("[name=typedValue]");
  const controls=dataEditor({field,group,button,el,catalog:{types:[]},graph:{document:{}}});
  let value=controls.initial(s);
  const draw=()=>{panel.replaceChildren();controls.literal(panel,"Answer",s,value,v=>{value=v;input.value=JSON.stringify(v);},draw);};
  input.value=JSON.stringify(value);draw();
}

export function toolSchemaEditor(panel, label, schema, types, update, refresh) {
  const controls=dataEditor({field,group,button,el,catalog:{types},graph:{document:{}},changed:()=>{}});
  controls.schema(panel,label,schema,update,refresh,true);
}
