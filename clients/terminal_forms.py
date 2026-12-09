"""Session settings and read-only terminal dialogs."""

from rich.text import Text
from textual.containers import Horizontal, VerticalScroll
from textual.screen import ModalScreen
from textual.widgets import Button, Checkbox, Input, Label, Static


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


def display_text(value):
    """Render external text literally, including terminal and bidi controls."""
    from unicodedata import category
    return "".join(c if c in "\n\t" or category(c) not in ("Cc", "Cf", "Cs") else "�" for c in str(value))


class Review(ModalScreen):
    BINDINGS = [("escape", "dismiss", "Back")]

    def __init__(self, title, body):
        super().__init__()
        self.heading, self.body = title, body

    def compose(self):
        with VerticalScroll(id="dialog"):
            yield Label(self.heading, classes="title")
            yield Static(display_text(self.body), markup=False)
            with Horizontal(classes="actions"):
                yield Button("Back", id="back")

    def on_button_pressed(self, event):
        self.dismiss()
