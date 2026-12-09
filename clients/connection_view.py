"""Offline server connection manager."""

import asyncio

from rich.text import Text
from textual.app import ComposeResult
from textual.containers import Horizontal, Vertical
from textual.widgets import Button, Input, Label, Select, Static
import websocket

from connections import (
    connection_error,
    endpoint,
    installed_url,
    local_credential,
    open_service,
)


class ServerManager(Vertical):
    DEFAULT_CSS = """
    ServerManager { height: auto; max-width: 76; padding: 0 1; }
    ServerManager Horizontal { height: auto; }
    ServerManager Button { min-width: 8; width: auto; }
    """

    def __init__(self, store):
        super().__init__()
        self.store = store
        self.key = None
        self.confirm_remove = False

    def compose(self) -> ComposeResult:
        yield Label("Server connections", classes="title")
        yield Select([], prompt="New connection", id="saved")
        yield Input(placeholder="Connection name", id="server-name", max_length=80)
        yield Input(placeholder="Server hostname or secure address", id="address")
        yield Input(
            password=True,
            placeholder="Runner token · leave blank to keep the saved credential",
            id="runner",
        )
        with Horizontal():
            yield Button("Connect", variant="primary", id="use-server")
            yield Button("Test", id="test-server")
            yield Button("Save", id="save-server")
            yield Button("New", id="new-server")
        with Horizontal():
            yield Button("Use local server", id="local-server")
            yield Button("Set default", id="default-server")
            yield Button("Remove", id="remove-server")
        yield Static(
            "Enter the address and runner token from your server administrator, or choose your local installation.",
            markup=False,
            id="server-message",
        )

    def message(self, value):
        self.query_one("#server-message", Static).update(value)

    def load(self, key):
        config = self.store.config()
        key = key if key in config["connections"] else None
        self.key = key
        self.confirm_remove = False
        selection = self.query_one("#saved", Select)
        selection.set_options(
            [
                (
                    Text(
                        p["name"]
                        + (
                            " · default"
                            if k == config.get("default_connection")
                            else ""
                        )
                    ),
                    k,
                )
                for k, p in config["connections"].items()
            ]
        )
        selection.value = key or Select.NULL
        profile = config["connections"].get(key, {})
        self.local = profile.get("credential") == "local"
        self.query_one("#server-name", Input).value = profile.get("name", "")
        self.query_one("#address", Input).value = profile.get("endpoint", "")
        self.query_one("#runner", Input).value = ""
        for control in ("default-server", "remove-server"):
            self.query_one("#" + control).disabled = not key

    def on_mount(self):
        self.load(
            self.app.profile or self.store.config().get("default_connection") or None
        )

        if not self.key and not self.store.config()["connections"]:
            try:
                address = installed_url()
                if local_credential(address):
                    self.local = True
                    self.query_one("#server-name", Input).value = "Local workstation"
                    self.query_one("#address", Input).value = address
                    self.message(
                        "Found your local installation. Choose Connect to use its runner access."
                    )
            except (ValueError, OSError):
                self.message(
                    "Local settings could not be read. Run xin-agent doctor, or enter a remote server address."
                )

    def on_input_changed(self, event):
        self.confirm_remove = False
        self.app.reconnect_at = 0

    def on_select_changed(self, event):
        if event.select.id == "saved" and event.value == event.select.value:
            key = None if event.value is Select.NULL else event.value
            if self.key != key:
                self.app.reconnect_at = 0
                self.load(key)
                self.message(
                    "Saved connection · availability unchecked"
                    if key
                    else "New connection"
                )

    async def on_button_pressed(self, event):
        event.stop()
        self.app.reconnect_at = 0
        action = event.button.id
        try:
            if action == "local-server":
                address = installed_url()
                if not local_credential(address):
                    self.message(
                        "No local runner credential found. On the server run xin-agent setup, or enter a remote address and token."
                    )
                    return
                existing = next(
                    (
                        k
                        for k, p in self.store.config()["connections"].items()
                        if p["credential"] == "local" and p["endpoint"] == address
                    ),
                    None,
                )
                self.load(existing)
                self.local = True
                if not existing:
                    self.query_one("#server-name", Input).value = "Local workstation"
                    self.query_one("#address", Input).value = address
                self.message(
                    "Local installation found. Choose Connect to check readiness."
                )
                return
            if action == "new-server":
                self.load(None)
                self.message("Enter a name, server address and runner credential.")
                return
            if action == "default-server":
                self.store.remember(
                    self.key, self.store.config()["connections"][self.key]
                )
                self.load(self.key)
                self.message("Default connection saved.")
                return
            if action == "remove-server":
                if not self.confirm_remove:
                    self.confirm_remove = True
                    self.message(
                        "Press Remove again to delete this local profile and saved runner token."
                    )
                    return
                self.store.remove(self.key)
                self.load(None)
                self.message("Connection removed.")
                return
            name = self.query_one("#server-name", Input).value
            address = endpoint(self.query_one("#address", Input).value)
            token = self.query_one("#runner", Input).value
            old = self.store.config()["connections"].get(self.key, {})
            local = self.local and address == installed_url() and not token
            if action == "test-server":
                if not token:
                    if local:
                        token = local_credential(address)
                    elif old.get("endpoint") == address:
                        token = self.store.token(old)
                ws = await asyncio.to_thread(open_service, address, token)
                try:
                    self.message(
                        f"Verified {address} · protocol 1 · {len(ws.capabilities.get('features', []))} capabilities"
                    )
                finally:
                    ws.close()
                return
            key = self.store.save(name, address, token, self.key, local)
            self.load(key)
            if action == "use-server":
                self.app.exit(
                    (
                        self.app.entry_view
                        if self.app.entry_view in {"workflows", "activity", "pending"}
                        else "connect",
                        key,
                    )
                )
            else:
                self.message("Connection saved. Choose Test to verify access.")
        except (ValueError, KeyError, OSError, websocket.WebSocketException) as exc:
            self.message(connection_error(exc))
