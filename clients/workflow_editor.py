"""Operator view of the service-owned workflow catalog."""

import asyncio
import json
from copy import deepcopy
from difflib import unified_diff
import uuid

from workflow_forms import Contract, Properties, ResultFields, TemplateModel, display_text
from rich.text import Text
from textual.app import ComposeResult
from textual.containers import Horizontal, Vertical, VerticalScroll
from textual.screen import ModalScreen
from textual.widgets import (
    Button,
    Collapsible,
    Input,
    Label,
    OptionList,
    Select,
    SelectionList,
    Static,
    TextArea,
)
from textual.widgets.option_list import Option


def ident():
    return uuid.uuid4().hex[:8]


def exits(descriptor):
    return [
        dict(
            id=ident() if descriptor["dynamicExits"] else name,
            label=name,
            to="$finish",
            value=None,
        )
        for name in descriptor["exits"]
    ]


TEMPLATES = {
    "Blank": [],
    "Conversational agent": [("Text input", "Message", "What would you like to do?"), ("Agent", "Assistant", "{{input}}")],
    "Single inference": [("Text input", "Request", "What should the model process?"), ("Inference", "Generate response", "{{input}}")],
    "Human approval": [("Text input", "Request", "What needs approval?"), ("Confirmation", "Review request", "Approve {{input}}?")],
    "Independent review": [("Text input", "Request", "What should be reviewed?"), ("Inference", "Generate", "{{input}}"), ("Inference", "Review", "Review this response: {{input}}")],
    "Callable workflow": [("Text input", "Message", "Enter text to return")],
}


def template(name, descriptors):
    rows = []
    for kind, title, prompt in TEMPLATES[name]:
        row = dict(id=ident(), kind=kind, title=title, text=prompt, routes=exits(descriptors[kind]), history=kind == "Agent")
        if rows:
            rows[-1]["routes"][0]["to"] = row["id"]
        rows.append(row)
    draft = {"start": rows[0]["id"] if rows else "", "rows": rows}
    if name == "Callable workflow":
        draft["callable"] = dict(description="Return the supplied text", input={"type": "string"}, output={"type": "string"}, grants=[])
    return draft


def describe(design):
    if not design:
        return []
    lines = [design["title"], "Start → " + design["start"]]
    if design.get("callable"):
        lines.append("Callable contract · " + json.dumps(design["callable"], sort_keys=True))
    for row in design["rows"]:
        lines.append(f"[{row['id']}] {row['kind']} · {row['title']}")
        lines.extend(
            f"  {key} = {value}"
            for key, value in row.items()
            if key not in {"routes", "kind", "title", "id"}
            and value not in (None, [], "")
        )
        lines.extend(
            f"  [{r['id']}] {r['label']} → {r.get('to') or '?'}  {r.get('value') or ''}"
            for r in row["routes"]
        )
    return lines


class Review(ModalScreen):
    BINDINGS = [("escape", "dismiss", "Back")]

    def __init__(self, title, body, action=None):
        super().__init__()
        self.heading, self.body, self.action = title, body, action

    def compose(self):
        with VerticalScroll(id="dialog"):
            yield Label(self.heading, classes="title")
            yield Static(display_text(self.body), markup=False)
            with Horizontal(classes="actions"):
                yield Button("Back", id="back")
                if self.action:
                    yield Button(self.action, id="proceed", variant="primary")

    def on_button_pressed(self, event):
        self.dismiss(event.button.id == "proceed")


class WorkflowEditor(ModalScreen):
    BINDINGS = [("escape", "leave", "Close editor")]
    CSS = """
    WorkflowEditor { background: $surface; }
    #edit-layout { height: 1fr; }
    #edit-list { width: 37%; min-width: 23; padding: 0 1; border-right: solid $primary; }
    #edit-fields { width: 1fr; padding: 0 1; }
    #edit-rows { height: auto; min-height: 4; max-height: 14; }
    #block-settings { height: auto; }
    #edit-text { height: 5; }
    #edit-tools { height: auto; max-height: 8; }
    #edit-state { height: auto; max-height: 5; color: $accent; }
    WorkflowEditor .buttons { height: auto; layout: grid; grid-size: 2; grid-rows: 3; grid-gutter: 0 1; }
    WorkflowEditor .buttons Button { width: 1fr; min-width: 1; }
    """

    def __init__(self, rpc, authorized):
        super().__init__()
        self.rpc, self.authorized = rpc, authorized
        self.design = self.row = self.route = None
        self.record = {}
        self.revision = 0
        self.dirty = False
        self.timer = None
        self.saving = asyncio.Lock()

    def compose(self) -> ComposeResult:
        yield Label("Manage workflows", classes="title")
        with Horizontal(id="edit-layout"):
            with VerticalScroll(id="edit-list"):
                yield Input(
                    placeholder="Operator token", password=True, id="edit-token"
                )
                yield Button("Unlock", id="unlock")
                yield Select([], prompt="Open workflow", id="edit-catalog")
                with Collapsible(title="Create or duplicate workflow", id="create-section", collapsed=False):
                    yield Input(placeholder="New workflow ID", id="edit-id", max_length=64)
                    yield Select([], prompt="Starting template", id="edit-template")
                    with Horizontal(classes="buttons"):
                        yield Button("Create", id="edit-create")
                        yield Button("Duplicate", id="edit-copy")
                yield Label("Workflow structure")
                yield OptionList(id="edit-rows")
                yield Select([], prompt="Block type", id="edit-kind")
                with Horizontal(classes="buttons"):
                    yield Button("Add block", id="edit-append")
                    yield Button("Insert on exit", id="edit-insert")
                with Collapsible(title="Arrange blocks"):
                    yield Static("Routes determine execution order. Row order only changes this list.")
                    with Horizontal(classes="buttons"):
                        for key, label in [("entry", "Set as start"), ("duplicate", "Duplicate block"), ("up", "Row up"),
                                           ("down", "Row down"), ("delete", "Remove block")]:
                            yield Button(label, id="edit-" + key)
                yield Select([], prompt="Draft test model", id="edit-test-model")
                with Horizontal(classes="buttons"):
                    for key, label in [("check", "Validate"), ("try", "Test draft"), ("publish", "Publish")]:
                        yield Button(label, id="edit-" + key)
                with Collapsible(title="Revisions and recovery"):
                    yield Select([], prompt="Published history", id="edit-history")
                    with Horizontal(classes="buttons"):
                        for key, label in [("inspect", "Inspect revision"), ("restore", "Restore draft"), ("compare", "Compare"),
                                           ("unpublish", "Unpublish"), ("reload", "Reload draft"), ("discard", "Discard draft"),
                                           ("convert", "Convert legacy agent")]:
                            yield Button(label, id="edit-" + key)
            with VerticalScroll(id="edit-fields"):
                with Collapsible(title="Workflow details"):
                    yield Input(placeholder="Workflow title", id="edit-title")
                yield Button("Reusable workflow settings", id="edit-contract")
                with Collapsible(title="Advanced · contract JSON"):
                    yield Input(placeholder="Callable contract (JSON, optional)", id="edit-callable")
                with Vertical(id="block-settings"):
                    yield Label("Block title")
                    yield Input(id="edit-block-title")
                    yield Label("Question, prompt, or value")
                    yield TextArea(id="edit-text")
                    yield Button("Block properties", id="edit-properties")
                    with Collapsible(title="Advanced · module settings", id="module-advanced"):
                        yield Label("", id="config-schema")
                        yield Input(placeholder="Activity configuration (JSON object)", id="edit-configuration")
                    with Collapsible(title="Use a workflow value"):
                        yield Select([], prompt="Property to bind", id="edit-bind-to")
                        yield Select([], prompt="Insert input value", id="edit-binding")
                    yield Select([], prompt="Provider connection", id="edit-provider-choice")
                    yield Input(placeholder="Provider name or {{binding}}", id="edit-provider")
                    yield Input(placeholder="Model identifier or {{binding}}", id="edit-model-id")
                    yield Select([], prompt="Discovered models", id="edit-discovered")
                    yield Button("Discover models", id="edit-discover")
                    yield Static("", id="model-capabilities", markup=False)
                    yield Button("Inference settings", id="edit-settings")
                    with Collapsible(title="Advanced · inference options", id="inference-advanced"):
                        yield Input(placeholder="Inference settings as JSON (optional)", id="edit-inference")
                    yield Select([], prompt="Legacy model profile", id="edit-model")
                    yield Label("Agent tools", id="tools-heading")
                    yield SelectionList(id="edit-tools")
                    yield Static("", markup=False, id="tool-details")
                    yield Label("Skills", id="skills-heading")
                    yield SelectionList(id="edit-skills")
                    yield Button("Structured result fields", id="edit-result-fields")
                    with Collapsible(title="Advanced · result field shorthand", id="schema-advanced"):
                        yield Input(
                            placeholder="Result fields, e.g. findings:string, count:number",
                        id="edit-schema",
                    )
                    yield Select(
                        [("Include conversation", "yes"), ("Current inputs only", "no")],
                        prompt="History",
                        id="edit-memory",
                    )
                    yield Input(placeholder="Variable name", id="edit-variable")
                    yield Select([], prompt="Operation", id="edit-op")
                    yield Input(placeholder="Compare against", id="edit-operand")
                    with Collapsible(title="Routing and access", collapsed=True):
                        yield Select([], prompt="Choose exit", id="edit-route")
                        yield Input(placeholder="Exit label", id="edit-label")
                        yield Select([], prompt="Destination block", id="edit-target")
                        yield Static("", id="edit-target-inputs", markup=False)
                        yield Input(
                            placeholder="Value to pass or return (defaults to block output)",
                            id="edit-value",
                        )
                        yield Select([("Inherit available resources", "inherit"), ("Restrict to selection", "restrict")], prompt="Route access", id="edit-access")
                        yield SelectionList(id="edit-resources")
                        with Collapsible(title="Advanced · resource identifiers", id="grants-advanced"):
                            yield Input(placeholder="Allowed resources on this route (comma-separated, * to inherit)", id="edit-grants")
                        yield Select([], prompt="Finish behavior", id="edit-finish")
                        with Horizontal(classes="buttons"):
                            yield Button("Add exit", id="edit-add-exit")
                            yield Button("Remove exit", id="edit-del-exit")
        yield Static("", id="edit-state", markup=False)
        yield Button("Close editor", id="edit-close")

    def state(self, text):
        if not self.app.admin_ws:
            self.query_one("#unlock").display = self.query_one(
                "#edit-token"
            ).display = True
        self.query_one("#edit-state", Static).update(display_text(text))

    async def on_mount(self):
        if self.authorized:
            await self.load_catalog()

    async def load_catalog(self):
        try:
            self.catalog = await self.rpc("list")
        except (OSError, ValueError) as e:
            self.state(str(e))
            return
        self.query_one("#edit-token").display = self.query_one("#unlock").display = (
            False
        )
        self.select(
            "catalog",
            [(i, i) for i in self.catalog["workflows"]],
            self.design and self.design["id"],
        )
        self.model_details = {}
        self.descriptors = {b["kind"]: b for b in self.catalog["blocks"]}
        self.select("template", [(name, name) for name, rows in TEMPLATES.items() if all(kind in self.descriptors for kind, *_ in rows)], "Blank")
        self.select("kind", [(i, i) for i in self.descriptors], "Text input")
        self.state(
            "\n".join(self.catalog["diagnostics"].values())
            or "Open a workflow or create one."
        )

    def select(self, key, options, selected):
        widget = self.query_one("#edit-" + key, Select)
        with widget.prevent(Select.Changed):
            widget.set_options([(Text(display_text(label)), value) for label, value in options])
            widget.value = (
                selected if selected in [v for _, v in options] else Select.NULL
            )

    def field(self, key, value):
        widget = self.query_one("#edit-" + key, Input)
        with widget.prevent(Input.Changed):
            widget.value = value or ""

    async def open_design(self, name):
        if not await self.flush():
            return
        self.record = await self.rpc("get", id=name)
        draft = self.record["draft"]
        self.revision = draft["revision"] if draft else 0
        self.design = deepcopy(draft["design"] if draft else self.record["design"])
        self.query_one("#edit-convert").display = bool(
            self.record.get("conversion") and not self.design
        )
        self.row = self.route = None
        self.select("history", [(v[:18], v) for v in self.record["history"]], None)
        self.query_one("#create-section", Collapsible).collapsed = True
        self.draw()
        self.state(
            "Saved draft"
            if draft
            else "Published workflow"
            if self.design
            else "Legacy definition · read only"
        )
        if not self.design and self.record.get("legacyDefinition"):
            self.app.push_screen(
                Review("Legacy workflow", self.record["legacyDefinition"])
            )

    def draw(self):
        rows = self.design["rows"] if self.design else []
        if self.row not in rows:
            self.row = rows[0] if rows else None
        self.draw_listing(rows)
        uses_model = any(
            "model" in self.descriptors[r["kind"]]["fields"]
            and r.get("model", "session.model") == "session.model"
            for r in rows
        )
        model_picker = self.query_one("#edit-test-model", Select)
        model_picker.display = uses_model and bool(self.record.get("models"))
        options = [(model, model) for model in self.record.get("models", [])]
        if uses_model:
            self.select(
                "test-model",
                options,
                model_picker.value
                if model_picker.value in [v for _, v in options]
                else "default",
            )
        self.field("title", self.design and self.design["title"])
        contract = self.design and self.design.get("callable")
        self.field("callable", json.dumps(contract) if contract else "")
        self.query_one("#edit-callable").remove_class("invalid-config")
        self.query_one("#edit-fields").display = self.design is not None
        self.query_one("#block-settings").display = self.row is not None
        if not self.row:
            return
        self.draw_fields()

    def draw_listing(self, rows):
        titles = {r["id"]: r["title"] for r in rows}
        listing = self.query_one("#edit-rows", OptionList)
        listing.clear_options()
        for r in rows:
            start = "▶ " if r["id"] == self.design["start"] else ""
            text = f"{start}{r['title']} · {r['kind']}"
            for link in r["routes"]:
                dest = link.get("to")
                target = (
                    titles[dest]
                    if dest in titles
                    else "Finish"
                    if dest == "$finish"
                    else "Choose destination"
                )
                text += f"\n  {link['label']} → {target}"
            listing.add_option(Option(Text(display_text(text)), id=r["id"]))
        if self.row in rows:
            listing.highlighted = listing.get_option_index(self.row["id"])

    def draw_fields(self):
        r = self.row
        self.field("block-title", r["title"])
        area = self.query_one("#edit-text", TextArea)
        with area.prevent(TextArea.Changed):
            area.text = r["text"]
        descriptor = self.descriptors[r["kind"]]
        fields = descriptor["fields"]
        schema = descriptor.get("configuration") or []
        label = self.query_one("#config-schema", Label)
        config = self.query_one("#edit-configuration", Input)
        config.display = label.display = bool(schema)
        config.remove_class("invalid-config")
        self.query_one("#edit-properties").display = self.query_one("#module-advanced").display = bool(schema)
        if schema:
            label.update(", ".join(
                f"{f['name']} ({f['type']}" + (f", {f['minimum']}–{f['maximum']})" if f.get("minimum") is not None else ")")
                for f in schema
            ))
            self.field("configuration", json.dumps(r.get("configuration") or {f["name"]: f["default"] for f in schema}))
        for key in (
            "model",
            "tools",
            "memory",
            "schema",
            "variable",
            "op",
            "operand",
            "text",
        ):
            self.query_one("#edit-" + key).display = key in fields
        providers = self.catalog.get("providers", [])
        named = "model" in fields and bool(providers or r.get("provider"))
        for key in ("provider-choice", "provider", "model-id", "discover", "discovered", "inference"):
            self.query_one("#edit-" + key).display = named
        self.query_one("#edit-settings").display = self.query_one("#inference-advanced").display = named
        self.query_one("#edit-model").display = "model" in fields and bool(self.record.get("models")) and not r.get("provider")
        self.query_one("#edit-result-fields").display = self.query_one("#schema-advanced").display = "schema" in fields
        self.select("provider-choice", [(p["id"] + ("" if p["capabilities"]["authenticated"] else " (authentication required)"), p["id"]) for p in providers], r.get("provider"))
        self.model_summary()
        self.field("provider", r.get("provider"))
        self.field("model-id", r.get("model") if r.get("provider") else "")
        self.select("discovered", [], None)
        self.field("inference", json.dumps({k: r[k] for k in ("reasoningEffort", "maxOutputTokens", "contextBytes", "temperature", "skills", "providerOptions") if k in r}))
        self.select(
            "model",
            [("Session model", "session.model")]
            + [(model, model) for model in self.record.get("models", [])],
            r.get("model", "session.model"),
        )
        self.select(
            "memory",
            [("Include conversation", "yes"), ("Current inputs only", "no")],
            "yes" if r.get("history") else "no",
        )
        tools = self.query_one("#edit-tools", SelectionList)
        self.query_one("#tools-heading").display = tools.display
        heading = self.query_one("#tools-heading", Label)
        heading.update("Callable workflow" if r["kind"] == "Call workflow" else "Tools")
        available = [t for t in self.catalog["tools"] if r["kind"] not in ("Call workflow", "Inference") or t.startswith("workflow:")]
        with tools.prevent(SelectionList.SelectedChanged):
            tools.clear_options().add_options(
                [(Text(("Workflow · " + t.split(":", 1)[1].partition("@")[0]) if t.startswith("workflow:") else t),
                  t, t in (r.get("tools") or [])) for t in dict.fromkeys(available + (r.get("tools") or []))]
            )
        self.tool_details()
        skills = self.query_one("#edit-skills", SelectionList)
        options = sorted({g[6:] for g in self.catalog.get("resources", []) if g.startswith("skill/")} | set(r.get("skills") or []))
        self.query_one("#skills-heading").display = skills.display = named and bool(options)
        with skills.prevent(SelectionList.SelectedChanged):
            skills.clear_options().add_options([(Text(skill), skill, skill in (r.get("skills") or [])) for skill in options])
        self.field(
            "schema", ", ".join(f"{k}:{v}" for k, v in (r.get("schema") or {}).items())
        )
        self.field("variable", r.get("variable"))
        self.field("operand", r.get("operand"))
        ops = (
            ["set", "add"]
            if "variable" in fields
            else ["equals", "greater", "atLeast"]
        )
        self.select("op", [(x, x) for x in ops], r.get("op"))
        refs = [("Incoming value", "{{input}}")]
        for source in self.design["rows"]:
            key = source["id"]
            refs.append((source["title"] + " · output", "{{" + key + ".result}}"))
            output_fields = source.get("schema") or {}
            if source["kind"] == "Call workflow" and len(source.get("tools") or []) == 1:
                output_fields = self.catalog.get("callableOutputs", {}).get(source["tools"][0], {}).get("properties", {})
            refs.extend(
                (source["title"] + " · " + f, "{{" + key + "." + f + "}}")
                for f in output_fields
            )
            if source.get("variable"):
                refs.append(
                    (
                        "Variable · " + source["variable"],
                        "{{vars." + source["variable"] + "}}",
                    )
                )
        destinations = [("Prompt or value", "text")]
        if "model" in fields:
            destinations.extend([("Provider connection", "provider"), ("Model identifier", "model"), ("Reasoning effort", "reasoningEffort")])
        self.select("bind-to", destinations, "text")
        self.select("binding", refs, None)
        self.draw_routes()

    def model_summary(self):
        r = self.row
        widget = self.query_one("#model-capabilities", Static)
        widget.display = bool(r.get("provider"))
        info = self.model_details.get((r.get("provider"), r.get("model")), {})
        widget.update(f"Tools: {info.get('toolCalling', 'unknown')} · Structured output: {info.get('structuredOutput', 'unknown')} · Reasoning: {info.get('reasoning', 'unknown')}")

    def tool_details(self):
        details = []
        for binding in self.row.get("tools") or []:
            contract = self.catalog.get("callables", {}).get(binding)
            if contract:
                def summary(schema):
                    fields = schema.get("properties") or {}
                    return schema["type"] + (" (" + ", ".join(fields) + ")" if fields else "")
                details.append(f"{contract['name']} · {contract['description']}\nInput: {summary(contract['input'])} → Output: {summary(contract['output'])}\nRevision: {contract['version']}\nResources: {', '.join(contract['grants']) or 'none'}")
        widget = self.query_one("#tool-details", Static)
        widget.display = bool(details)
        widget.update(display_text("\n\n".join(details)))

    def draw_routes(self):
        routes = self.row["routes"]
        if self.route not in routes:
            self.route = routes[0] if routes else None
        self.select(
            "route",
            [(r["label"] or r["id"], r["id"]) for r in routes],
            self.route and self.route["id"],
        )
        self.field("label", self.route and self.route["label"])
        self.field("value", self.route and self.route.get("value"))
        finishing = self.route and self.route.get("to") == "$finish"
        self.query_one("#edit-finish").display = bool(finishing)
        self.query_one("#edit-grants").display = bool(self.route and not finishing)
        grants = self.route and self.route.get("grants")
        visible = bool(self.route and not finishing)
        self.query_one("#edit-access").display = self.query_one("#grants-advanced").display = visible
        self.select("access", [("Inherit available resources", "inherit"), ("Restrict to selection", "restrict")], "inherit" if grants is None else "restrict")
        resources = self.query_one("#edit-resources", SelectionList)
        resources.display = visible and grants is not None
        with resources.prevent(SelectionList.SelectedChanged):
            resources.clear_options().add_options([(Text(g), g, g in (grants or [])) for g in sorted(set(self.catalog.get("resources", [])) | set(grants or []))])
        self.field("grants", "*" if grants is None else ", ".join(grants))
        self.select(
            "finish",
            [("Return a reply", "reply"), ("Finish this branch silently", "silent")],
            "silent" if self.route and self.route.get("value") == "" else "reply",
        )
        target = next(
            (
                r
                for r in self.design["rows"]
                if self.route and r["id"] == self.route.get("to")
            ),
            None,
        )
        self.query_one("#edit-target-inputs", Static).update(
            ("Destination input · " + target["text"]) if target else ""
        )
        self.select(
            "target",
            [("Finish", "$finish")]
            + [(r["title"] + " · " + r["id"], r["id"]) for r in self.design["rows"]],
            self.route and self.route.get("to"),
        )

    def changed(self):
        self.dirty = True
        self.state("Saving…")
        if self.timer:
            self.timer.stop()
        self.timer = self.set_timer(0.45, lambda: self.call_later(self.flush))

    async def flush(self):
        async with self.saving:
            if self.query_one("#edit-inference").has_class("invalid-config") or self.query_one("#edit-configuration").has_class("invalid-config") or self.query_one("#edit-callable").has_class("invalid-config"):
                return False
            if not self.dirty:
                return True
            snapshot = deepcopy(self.design)
            try:
                saved = await self.rpc(
                    "save",
                    id=snapshot["id"],
                    revision=self.revision,
                    design=snapshot,
                    published=self.record.get("published"),
                )
            except (ValueError, OSError) as e:
                self.state(f"Couldn’t save · {e}. Your edits are still here.")
                return False
            self.revision = saved["revision"]
            self.draw_listing(self.design["rows"])
            self.record["draft"] = saved
            self.dirty = self.design != snapshot
            self.state("Saving…" if self.dirty else "Draft saved · unpublished changes" if self.design != self.record.get("design") else "Saved · matches published revision")
            return True

    def on_input_changed(self, event):
        if not self.design:
            return
        key = event.input.id
        if key == "edit-title":
            self.design["title"] = event.value
        elif key == "edit-callable":
            try:
                if event.value.strip():
                    contract = json.loads(event.value)
                    if not isinstance(contract, dict):
                        raise ValueError()
                    self.design["callable"] = contract
                else:
                    self.design.pop("callable", None)
            except ValueError:
                event.input.add_class("invalid-config")
                self.state("Enter a JSON object describing the callable workflow.")
                return
            event.input.remove_class("invalid-config")
        elif not self.row:
            return
        elif key in {"edit-block-title", "edit-variable", "edit-operand"}:
            self.row[
                {
                    "edit-block-title": "title",
                    "edit-variable": "variable",
                    "edit-operand": "operand",
                }[key]
            ] = event.value
        elif key in {"edit-provider", "edit-model-id"}:
            self.row["provider" if key == "edit-provider" else "model"] = event.value
            self.model_summary()
            self.select("discovered", [], None)
        elif key == "edit-inference":
            keys = {"reasoningEffort", "maxOutputTokens", "contextBytes", "temperature", "skills", "providerOptions"}
            try:
                options = json.loads(event.value or "{}")
                if not isinstance(options, dict) or not options.keys() <= keys:
                    raise ValueError()
            except ValueError:
                event.input.add_class("invalid-config")
                self.state("Expected JSON with reasoningEffort, maxOutputTokens, contextBytes or temperature.")
                return
            event.input.remove_class("invalid-config")
            for name in keys:
                self.row.pop(name, None)
            self.row.update(options)
        elif key == "edit-configuration":
            try:
                config = json.loads(event.value)
                schema = self.descriptors[self.row["kind"]].get("configuration") or []
                fields = {f["name"]: f for f in schema}

                def accepts(key, value):
                    field = fields.get(key)
                    if field is None:
                        return False
                    if field["type"] == "Boolean":
                        return type(value) is bool
                    if field["type"] == "String" and isinstance(value, str):
                        value = len(value.encode("utf-16-le")) // 2
                    elif field["type"] != "Int32" or type(value) is not int:
                        return False
                    return field["minimum"] <= value <= field["maximum"]

                if not isinstance(config, dict) or not all(accepts(k, v) for k, v in config.items()):
                    raise ValueError()
            except ValueError:
                self.state("Enter a JSON object with the displayed field names, types and limits.")
                self.query_one("#edit-configuration").add_class("invalid-config")
                return
            self.query_one("#edit-configuration").remove_class("invalid-config")
            self.row["configuration"] = config
        elif key == "edit-schema":
            self.row["schema"] = {
                k.strip(): v.strip()
                for part in event.value.split(",")
                if ":" in part
                for k, v in [part.split(":", 1)]
            }
        elif key == "edit-grants" and self.route:
            if event.value.strip() == "*":
                self.route.pop("grants", None)
            else:
                self.route["grants"] = [key.strip() for key in event.value.split(",") if key.strip()]
        elif key in {"edit-label", "edit-value"} and self.route:
            self.route[key[5:]] = (
                event.value if key == "edit-label" else event.value or None
            )
        else:
            return
        self.changed()

    def on_selection_list_selected_changed(self, event):
        if event.selection_list.id == "edit-skills" and self.row:
            self.row["skills"] = list(event.selection_list.selected)
            self.changed()
            return
        if event.selection_list.id == "edit-resources" and self.route:
            self.route["grants"] = list(event.selection_list.selected)
            self.changed()
            return
        if (
            event.selection_list.id == "edit-tools"
            and self.row
            and "tools" in self.descriptors[self.row["kind"]]["fields"]
        ):
            self.row["tools"] = list(event.selection_list.selected)
            self.tool_details()
            self.changed()

    def on_text_area_changed(self, event):
        if self.row:
            self.row["text"] = event.text_area.text
            self.changed()

    async def on_select_changed(self, event):
        value = event.value
        if not isinstance(value, str):
            return
        key = event.select.id
        if key == "edit-catalog":
            await self.open_design(value)
            return
        if not self.row:
            return
        if key == "edit-route":
            self.route = next(r for r in self.row["routes"] if r["id"] == value)
            self.draw_routes()
            return
        if key == "edit-access" and self.route:
            if value == "inherit":
                self.route.pop("grants", None)
            else:
                self.route.setdefault("grants", [])
            self.draw_routes()
        elif key == "edit-target" and self.route:
            self.route["to"] = value
            self.draw_routes()
        elif key == "edit-finish" and self.route:
            self.route["value"] = (
                "" if value == "silent" else self.route.get("value") or None
            )
            self.draw_routes()
        elif key == "edit-binding":
            target = self.query_one("#edit-bind-to", Select).value
            if target in ("provider", "model", "reasoningEffort"):
                self.row[target] = value
                self.changed()
                self.draw_fields()
            else:
                self.query_one("#edit-text", TextArea).insert(value)
            return
        elif key == "edit-provider-choice":
            self.row["provider"] = value
            self.model_summary()
            self.field("provider", value)
            self.select("discovered", [], None)
        elif key == "edit-discovered":
            self.row["model"] = value
            self.model_summary()
            self.field("model-id", value)
        elif key == "edit-memory":
            self.row["history"] = value == "yes"
        elif key in {"edit-model", "edit-op"}:
            self.row[key[5:]] = value
        else:
            return
        self.changed()

    def on_option_list_option_selected(self, event):
        if event.option_list.id == "edit-rows" and self.design:
            self.row = next(
                r for r in self.design["rows"] if r["id"] == event.option.id
            )
            self.route = None
            self.draw()
            event.stop()

    async def action_leave(self):
        if await self.flush():
            self.dismiss(None)

    async def on_button_pressed(self, event):
        event.stop()
        try:
            await self.button(event.button.id)
        except (OSError, ValueError) as e:
            self.state(str(e))

    async def button(self, key, *, confirmed=False):
        if not confirmed and key in ("edit-delete", "edit-restore"):
            async def proceed(ok):
                if ok:
                    await self.button(key, confirmed=True)
            body = "Remove this block and disconnect incoming routes?" if key == "edit-delete" else "Replace the draft with this revision? Existing executions keep their pinned definitions."
            self.app.push_screen(Review("Remove block" if key == "edit-delete" else "Restore draft", body, "Confirm"), proceed)
            return
        if key == "edit-result-fields" and self.row:
            def apply_fields(fields):
                if fields is not None:
                    self.row["schema"] = fields
                    self.changed()
                    self.draw()
            self.app.push_screen(ResultFields(self.row.get("schema")), apply_fields)
            return
        if key == "edit-contract" and self.design:
            def apply_contract(result):
                if result is None:
                    return
                if result:
                    self.design["callable"] = result
                else:
                    self.design.pop("callable", None)
                self.changed()
                self.draw()
            self.app.push_screen(Contract(self.design.get("callable"), self.catalog.get("resources", [])), apply_contract)
            return
        if key in {"edit-settings", "edit-properties"} and self.row:
            row = self.row
            if key == "edit-settings":
                schema = [
                    dict(name="maxOutputTokens", label="Maximum output tokens", type="Int32", minimum=1, maximum=16384, optional=True),
                    dict(name="contextBytes", label="Context budget (bytes)", type="Int32", minimum=256, maximum=16128, optional=True),
                    dict(name="temperature", label="Temperature (when supported)", type="Float", minimum=0, maximum=2, optional=True),
                ]
                capability = next((p["capabilities"] for p in self.catalog.get("providers", []) if p["id"] == row.get("provider")), {})
                if capability.get("supportsReasoning", True) or row.get("reasoningEffort"):
                    schema.append(dict(name="reasoningEffort", label="Reasoning effort or workflow binding", type="String", optional=True))
                values = {f["name"]: row[f["name"]] for f in schema if f["name"] in row}
            else:
                schema = self.descriptors[row["kind"]]["configuration"]
                values = row.get("configuration") or {}
            def apply_properties(result):
                if result is None:
                    return
                if key == "edit-properties":
                    row["configuration"] = result
                else:
                    for f in schema:
                        row.pop(f["name"], None)
                    row.update(result)
                self.changed()
                self.draw()
            self.app.push_screen(Properties(row["title"], schema, values), apply_properties)
            return
        if key == "edit-discover":
            row = self.row
            provider = row.get("provider")
            if not provider or "{{" in provider:
                self.state("Select a configured provider to discover models.")
                return
            result = await self.rpc("models", provider=provider)
            if self.row is row and row.get("provider") == provider:
                self.model_details = {(provider, m["id"]): m.get("capabilities", {}) for m in result["models"]}
                self.model_summary()
                self.select("discovered", [(m["id"], m["id"]) for m in result["models"]], row.get("model"))
                self.state(result["status"] + " · Manual model IDs are accepted. Model capabilities may be unknown.")
            return
        if key == "edit-close":
            await self.action_leave()
            return
        if key == "unlock":
            token = self.query_one("#edit-token", Input)
            await self.app.unlock_editor(token.value)
            token.value = ""
            await self.load_catalog()
            return
        if key == "edit-reload" and self.design:

            async def reload_current(ok):
                if ok:
                    self.dirty = False
                    await self.open_design(self.design["id"])

            self.app.push_screen(
                Review(
                    "Reload server draft",
                    "Replace the local form with the current server draft?",
                    "Reload",
                ),
                reload_current,
            )
            return
        if not await self.flush():
            return
        if key in {"edit-create", "edit-copy"}:
            name = self.query_one("#edit-id", Input).value.strip()
            if not name or (key == "edit-copy" and not self.design):
                return
            design = (
                deepcopy(self.design)
                if key == "edit-copy"
                else template(self.query_one("#edit-template", Select).value, self.descriptors)
            )
            design.update(id=name, title=name)
            await self.rpc("save", id=name, revision=0, design=design)
            await self.load_catalog()
            await self.open_design(name)
            self.select("catalog", [(i, i) for i in self.catalog["workflows"]], name)
            model_row = next((r for r in design["rows"] if r["kind"] in ("Agent", "Inference")), None)
            if key == "edit-create" and model_row:
                self.row = next(r for r in self.design["rows"] if r["id"] == model_row["id"])
                self.draw()
                if self.catalog.get("providers"):
                    def bind(choice):
                        if choice:
                            for r in self.design["rows"]:
                                if r["kind"] in ("Inference", "Agent"):
                                    r["provider"], r["model"] = choice
                            self.changed()
                            self.draw()
                    self.app.push_screen(TemplateModel(self.catalog["providers"], self.rpc), bind)
                else:
                    self.state("Configure a connection with xin-agent provider add, then restart the service.")
            return
        if key == "edit-convert" and self.record.get("conversion") and not self.design:
            self.design = deepcopy(self.record["conversion"])
            self.dirty = True
            if await self.flush():
                self.draw()
            return
        if key in ("edit-restore", "edit-inspect"):
            revision = self.query_one("#edit-history", Select).value
            if not isinstance(revision, str):
                return
            version = await self.rpc("revision", id=self.record["id"], version=revision)
            if key == "edit-inspect":
                self.app.push_screen(Review("Published revision", "\n".join(describe(version.get("design"))) or version.get("native") or "Native workflow revision: " + revision))
                return
            if not version["design"]:
                self.state(
                    "This legacy revision is available to inspect as native Elsa JSON."
                )
                return
            self.design = version["design"]
            self.row = self.route = None
            self.dirty = True
            if await self.flush():
                self.draw()
            return
        if not self.design:
            return
        rows = self.design["rows"]
        r = self.row
        params = dict(
            id=self.design["id"],
            revision=self.revision,
            published=self.record.get("published"),
        )
        if key in {"edit-append", "edit-insert"}:
            if key == "edit-insert" and not self.route:
                return
            kind = self.query_one("#edit-kind", Select).value
            if not isinstance(kind, str):
                return
            fields = self.descriptors[kind]["fields"]
            item = dict(
                id=ident(),
                title=kind,
                kind=kind,
                text="{{input}}" if "model" in fields else "",
                routes=exits(self.descriptors[kind]),
                history="tools" in fields,
                op="set"
                if "variable" in fields
                else "equals"
                if "operand" in fields
                else None,
            )
            if not rows:
                self.design["start"] = item["id"]
            if key == "edit-insert":
                target = self.route.get("to")
                self.route["to"] = item["id"]
                for index, exit_route in enumerate(item["routes"]):
                    exit_route["to"] = target if index == 0 else None
                rows.insert(rows.index(r) + 1, item)
            else:
                if r and len(r["routes"]) == 1 and r["routes"][0]["to"] == "$finish":
                    r["routes"][0]["to"] = item["id"]
                rows.append(item)
            self.row = item
        elif key == "edit-duplicate" and r:
            self.row = deepcopy(r)
            self.row.update(id=ident(), title=r["title"] + " copy")
            rows.insert(rows.index(r) + 1, self.row)
        elif key == "edit-entry" and r:
            self.design["start"] = r["id"]
        elif key == "edit-delete" and r:
            rows.remove(r)
            for other in rows:
                for edge in other["routes"]:
                    if edge.get("to") == r["id"]:
                        edge["to"] = None
            if self.design["start"] == r["id"]:
                self.design["start"] = ""
        elif key in {"edit-up", "edit-down"} and r:
            i = rows.index(r)
            j = max(0, min(len(rows) - 1, i + (1 if key == "edit-down" else -1)))
            rows[i], rows[j] = rows[j], rows[i]
        elif key == "edit-add-exit" and r:
            dynamic = self.descriptors[r["kind"]]["dynamicExits"]
            if not dynamic and any(x["id"] == "failed" for x in r["routes"]):
                return
            self.route = dict(
                id=ident() if dynamic else "failed",
                label="New exit" if dynamic else "Failed",
                to=None,
            )
            r["routes"].append(self.route)
        elif key == "edit-del-exit" and self.route:
            r["routes"].remove(self.route)
        elif key == "edit-check":
            errors = (await self.rpc("check", **params))["errors"]
            by_id = {row["id"]: row for row in rows}
            if errors and errors[0].split(" · ")[0] in by_id:
                self.row = by_id[errors[0].split(" · ")[0]]
                self.route = None
                self.draw()
            for i, message in enumerate(errors):
                block_id, sep, detail = message.partition(" · ")
                if sep and block_id in by_id:
                    errors[i] = by_id[block_id]["title"] + ": " + detail
            self.state("\n".join(errors) or "Valid workflow")
            return
        elif key in {
            "edit-publish",
            "edit-unpublish",
            "edit-try",
            "edit-compare",
            "edit-discard",
        }:
            action = key[5:]
            before = describe(self.record.get("design"))
            after = describe(self.design)
            body = (
                "\n".join(
                    unified_diff(
                        before, after, fromfile="Published", tofile="Draft", lineterm=""
                    )
                )
                or "No differences."
            )
            if action == "try":
                picker = self.query_one("#edit-test-model", Select)
                if picker.display and isinstance(picker.value, str):
                    params["modelProfile"] = picker.value
                body = (
                    "Real model calls and tool actions run with the configured permissions.\n\n"
                    + "\n".join(after)
                )
            if action == "publish":
                body = "Publish an immutable revision? Existing sessions keep their pinned revision.\n\n" + body
            if action == "discard":
                body = (
                    "Discard the server draft and return to the published definition?"
                )
            if action == "unpublish":
                body = (
                    "Remove this workflow from the runner catalog and keep its draft?"
                )

            async def confirmed(ok):
                if not ok:
                    return
                try:
                    if (
                        action == "publish"
                        and self.record.get("draft")
                        and self.record["draft"]["basis"] != params["published"]
                    ):
                        rebased = await self.rpc("rebase", **params)
                        params["revision"] = rebased["revision"]
                        self.revision = rebased["revision"]
                    result = await self.rpc(action, **params)
                    if action == "try":
                        self.dismiss(result)
                    else:
                        await self.open_design(params["id"])
                except (OSError, ValueError) as error:
                    self.state(str(error))

            self.app.push_screen(
                Review(
                    action.title(),
                    body,
                    None if action == "compare" else action.title(),
                ),
                confirmed,
            )
            return
        else:
            return
        self.draw()
        self.dirty = True
        await self.flush()
