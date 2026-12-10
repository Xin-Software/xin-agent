import { schemaFields } from "./editor.mjs";

export function toolBuilder(form) {
  if (!form || form.dataset.ready) return;
  form.dataset.ready = "true";
  const controls = form.elements;
  const input = { type: "object", properties: { text: "string" } };
  const output = { type: "object", properties: { result: "string" } };
  const status = form.querySelector("[data-builder-status]");
  function draw() {
    for (const [key, schema] of [["input", input], ["output", output]]) {
      const container = form.querySelector(`[data-${key}-schema]`);
      container.replaceChildren();
      schemaFields(container, schema, draw, key === "input");
    }
    const stdin = controls.stdin.value;
    controls.stdin.replaceChildren(new Option("Complete input as JSON", ""));
    for (const key of Object.keys(input.properties))
      controls.stdin.add(new Option(key, key));
    controls.stdin.value = Object.hasOwn(input.properties, stdin) ? stdin : "";
  }
  function mode() {
    const python = controls.mode.value === "python";
    const packaged = controls.mode.value === "packaged";
    const json = python || (packaged && controls.protocol.value === "json-stdio");
    controls.stdin.disabled = json;
    controls.stdin.closest("label").hidden = json;
    for (const [section, visible] of [["script", python], ["packaged", packaged], ["program", !python && !packaged], ["command", !python], ["output", json]]) {
      const box = form.querySelector(`[data-${section}]`);
      box.hidden = box.disabled = !visible;
    }
  }
  controls.mode.onchange = controls.protocol.onchange = mode;
  form.querySelector("[data-load-source]").onchange = async (e) => {
    const file = e.target.files[0];
    if (!file) return;
    if (file.size > 65536) { status.textContent = "Choose a script up to 64 KiB."; return; }
    controls.source.value = await file.text();
  };
  form.onsubmit = async (event) => {
    event.preventDefault();
    const data = new FormData(form);
    data.set("input", JSON.stringify(input));
    if (!form.querySelector("[data-output]").disabled) data.set("output", JSON.stringify(output));
    const submit = form.querySelector('[type="submit"]');
    submit.disabled = true;
    status.textContent = "Registering…";
    try {
      const response = await fetch(form.action, { method: "POST", body: data });
      if (!response.ok) throw Error(await response.text());
      if (!response.redirected) throw Error("Registration response unavailable. Check the server before retrying.");
      location.assign(response.url);
    } catch (e) {
      status.textContent = e.message;
      submit.disabled = false;
    }
  };
  draw();
  mode();
}
