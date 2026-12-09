"""Terminal forms for the workflow editor. All edits apply to a draft copy."""

from copy import deepcopy

from rich.text import Text
from textual.containers import Horizontal, VerticalScroll
from textual.screen import ModalScreen
from textual.widgets import Button, Checkbox, Input, Label, Select, SelectionList, Static


class Properties(ModalScreen):
    BINDINGS = [("escape", "dismiss", "Cancel")]

    def __init__(self, title, schema, values):
        super().__init__()
        self.title_text, self.schema, self.values = title, schema, values

    def compose(self):
        with VerticalScroll(id="dialog"):
            yield Label(Text(self.title_text), classes="title")
            for i, f in enumerate(self.schema):
                value = self.values.get(f["name"], f.get("default"))
                key = f"property-{i}"
                label = f.get("label") or f["name"]
                if f["type"] == "Boolean":
                    yield Checkbox(Text(label), value=bool(value), id=key)
                else:
                    yield Label(Text(label))
                    yield Input(str(value) if value is not None else "", id=key,
                                type={"Int32": "integer", "Float": "number"}.get(f["type"], "text"))
            yield Static("", markup=False, id="property-error")
            with Horizontal(classes="actions"):
                yield Button("Cancel", id="cancel-form")
                yield Button("Apply", id="apply-form", variant="primary")

    def on_button_pressed(self, event):
        if event.button.id == "cancel-form":
            self.dismiss()
            return
        result = dict(self.values)
        for i, f in enumerate(self.schema):
            widget = self.query_one(f"#property-{i}")
            value = widget.value
            if value == "" and f.get("optional"):
                result.pop(f["name"], None)
                continue
            try:
                if f["type"] == "Int32":
                    value = int(value)
                elif f["type"] == "Float":
                    value = float(value)
                size = len(value.encode("utf-16-le")) // 2 if isinstance(value, str) else value
                if f.get("minimum") is not None and not f["minimum"] <= size <= f["maximum"]:
                    raise ValueError
            except ValueError:
                self.query_one("#property-error").update(f"{f['name']} requires {f['type']} between {f.get('minimum')} and {f.get('maximum')}.")
                widget.focus()
                return
            result[f["name"]] = value
        self.dismiss(result)


class Contract(ModalScreen):
    BINDINGS = [("escape", "dismiss", "Cancel")]
    TYPES = ("string", "number", "boolean", "object", "array")

    def __init__(self, contract, resources):
        super().__init__()
        self.value = deepcopy(contract or {"description": "", "input": {"type": "string"},
                                           "output": {"type": "string"}, "grants": []})
        self.resources = sorted(set(resources) | set(self.value["grants"]))
        self.enabled = contract is not None
        self.path = ["input"]

    def compose(self):
        with VerticalScroll(id="dialog"):
            yield Label("Reusable workflow", classes="title")
            yield Checkbox("Expose published revision as a callable workflow", self.enabled, id="call-enabled")
            yield Input(self.value["description"], placeholder="What does this workflow do?", id="call-description")
            yield Select([("Input parameters", "input"), ("Output fields", "output")],
                         allow_blank=False, value="input", id="call-side")
            yield Static("", markup=False, id="call-path")
            yield Select([(t.title(), t) for t in self.TYPES], allow_blank=False, value=self.node()["type"], id="call-type")
            yield Select([], prompt="Select a field", id="call-field")
            with Horizontal(classes="actions"):
                yield Button("Open field", id="field-open")
                yield Button("Parent", id="field-parent")
                yield Button("Remove field", id="field-remove")
            yield Input(placeholder="New field name", id="field-name")
            yield Button("Add field", id="field-add")
            yield Label("Resources available to the child")
            yield SelectionList(*[(Text(g), g, g in self.value["grants"]) for g in self.resources], id="call-grants")
            with Horizontal(classes="actions"):
                yield Button("Cancel", id="cancel")
                yield Button("Apply", id="apply", variant="primary")

    def node(self):
        node = self.value[self.path[0]]
        for part in self.path[1:]:
            if node["type"] == "array":
                node = node["items"]
            else:
                fields = node["properties"]
                if isinstance(fields[part], str):
                    fields[part] = {"type": fields[part]}
                node = fields[part]
        return node

    def on_mount(self):
        self.draw()

    def draw(self):
        node = self.node()
        self.query_one("#call-path").update(" → ".join(self.path))
        kind = self.query_one("#call-type", Select)
        with kind.prevent(Select.Changed):
            kind.value = node["type"]
        fields = self.query_one("#call-field", Select)
        names = list(node.get("properties", {})) if node["type"] == "object" else ["items"] if node["type"] == "array" else []
        fields.set_options([(Text(name), name) for name in names])
        if names:
            fields.value = names[0]
        for key in ("field-remove", "field-name", "field-add"):
            self.query_one("#" + key).display = node["type"] == "object"
        fields.display = self.query_one("#field-open").display = bool(names)
        self.query_one("#field-parent").disabled = len(self.path) == 1

    def on_select_changed(self, event):
        if event.value != event.select.value:
            return
        if event.select.id == "call-side":
            self.path = [event.value]
        elif event.select.id == "call-type":
            node = self.node()
            if node["type"] == event.value:
                return
            node.clear()
            node["type"] = event.value
            if event.value == "object":
                node["properties"] = {}
            if event.value == "array":
                node["items"] = {"type": "string"}
        else:
            return
        self.draw()

    def on_button_pressed(self, event):
        key = event.button.id
        name = self.query_one("#call-field", Select).value
        if key == "cancel":
            self.dismiss()
            return
        if key == "apply":
            self.value.update(description=self.query_one("#call-description", Input).value,
                              grants=list(self.query_one("#call-grants", SelectionList).selected))
            self.dismiss(self.value if self.query_one("#call-enabled", Checkbox).value else {})
            return
        if key == "field-parent" and len(self.path) > 1:
            self.path.pop()
        if key == "field-open" and isinstance(name, str):
            self.path.append(name)
        if key == "field-remove" and isinstance(name, str):
            self.node()["properties"].pop(name)
        if key == "field-add":
            field = self.query_one("#field-name", Input)
            name = field.value.strip()
            if not name or name in self.node()["properties"]:
                self.notify("Enter a unique field name.")
                return
            self.node()["properties"][name] = {"type": "string"}
            field.value = ""
            self.path.append(name)
        self.draw()


def display_text(value):
    """Render external text literally, including terminal and bidi controls."""
    from unicodedata import category
    return "".join(c if c in "\n\t" or category(c) not in ("Cc", "Cf", "Cs") else "�" for c in str(value))


class ResultFields(ModalScreen):
    BINDINGS = [("escape", "dismiss", "Cancel")]

    def __init__(self, fields):
        super().__init__()
        self.fields = dict(fields or {})

    def compose(self):
        with VerticalScroll(id="dialog"):
            yield Label("Structured result", classes="title")
            yield Select([], prompt="Existing field", id="result-existing")
            yield Input(placeholder="Field name", id="result-name")
            yield Select([(s.title(), s) for s in ("string", "number", "boolean")], value="string",
                         allow_blank=False, id="result-type")
            with Horizontal(classes="actions"):
                yield Button("Set field", id="set-field")
                yield Button("Remove", id="remove-field")
            with Horizontal(classes="actions"):
                yield Button("Cancel", id="cancel")
                yield Button("Apply", id="apply")

    def on_mount(self):
        self.refresh_fields()

    def refresh_fields(self):
        self.query_one("#result-existing", Select).set_options([(Text(f"{k} · {v}"), k) for k, v in self.fields.items()])

    def on_select_changed(self, event):
        if event.select.id == "result-existing" and isinstance(event.value, str):
            self.query_one("#result-name", Input).value = event.value
            self.query_one("#result-type", Select).value = self.fields[event.value]

    def on_button_pressed(self, event):
        if event.button.id == "cancel":
            self.dismiss()
        elif event.button.id == "apply":
            self.dismiss(self.fields)
        else:
            name = self.query_one("#result-name", Input).value.strip()
            if not name:
                self.notify("Enter a field name first.")
                return
            if event.button.id == "set-field":
                self.fields[name] = self.query_one("#result-type", Select).value
            else:
                self.fields.pop(name, None)
            self.refresh_fields()


class TemplateModel(ModalScreen):
    BINDINGS = [("escape", "dismiss", "Later")]

    def __init__(self, providers, discover):
        super().__init__()
        self.providers, self.discover = providers, discover

    def compose(self):
        with VerticalScroll(id="dialog"):
            yield Label("Choose the initial model", classes="title")
            yield Select([(Text(p["id"]), p["id"]) for p in self.providers], prompt="Provider connection", id="template-provider")
            yield Select([], prompt="Models", id="template-discovered")
            yield Input(placeholder="Model identifier", id="template-model")
            yield Static("You can change the model on each block.", markup=False, id="model-note")
            with Horizontal(classes="actions"):
                yield Button("Later", id="later")
                yield Button("Apply", id="apply")

    async def on_select_changed(self, event):
        if not isinstance(event.value, str):
            return
        if event.select.id == "template-discovered":
            self.query_one("#template-model", Input).value = event.value
            return
        picker = self.query_one("#template-discovered", Select)
        picker.set_options([])
        self.query_one("#template-model", Input).value = ""
        try:
            directory = await self.discover("models", provider=event.value)
            picker.set_options([(Text(m["id"]), m["id"]) for m in directory["models"]])
            self.query_one("#model-note").update(directory["status"].replace("_", " ") + " · You can also enter a model identifier.")
        except (OSError, ValueError):
            self.query_one("#model-note").update("Discovery unavailable. You can enter the model identifier manually.")

    def on_button_pressed(self, event):
        if event.button.id == "later":
            self.dismiss()
            return
        provider = self.query_one("#template-provider", Select).value
        model = self.query_one("#template-model", Input).value.strip()
        if isinstance(provider, str) and model:
            self.dismiss((provider, model))
        else:
            self.notify("Choose a connection and enter a model identifier.")
