#!/usr/bin/env -S uv run --script
# /// script
# requires-python = ">=3.10"
# dependencies = ["textual==8.2.8", "websocket-client==1.9.0"]
# ///
"""Interactive terminal client for Xin Agent's JSON-RPC service."""

import asyncio
from collections import deque
from datetime import datetime
import json
import stat
import ipaddress
import os
from pathlib import Path
import platform
import secrets
import socket
import subprocess
import time
import uuid
from urllib.parse import urlsplit

import websocket
from rich.text import Text
from textual.app import App, ComposeResult
from textual.containers import Horizontal, Vertical, VerticalScroll
from textual.css.query import NoMatches
from textual.reactive import reactive
from textual.screen import ModalScreen
from textual.widgets import Button, Footer, Header, Input, Label, Log, OptionList, Select, Static, Tree
from textual.widgets.option_list import Option

from xin import request
from rich.markdown import Markdown
from workflow_forms import Properties, display_text
from workflow_editor import WorkflowEditor, Review


def installed_url():
    return os.getenv("XIN_LOCAL_URL", f"http://127.0.0.1:{os.getenv('XIN_PORT', '7331')}").replace("http://", "ws://", 1) + "/v1/ws"


def local_credential(url, operator=False):
    if url != installed_url() or urlsplit(url).hostname != "127.0.0.1":
        return ""
    directory = Path(os.getenv("XDG_CONFIG_HOME", Path.home() / ".config")) / "xin-agent"
    path = directory / ("auth.json" if operator else "runner.token")
    try:
        if directory.resolve() != directory or directory.stat().st_uid != os.getuid() or stat.S_IMODE(directory.stat().st_mode) != 0o700:
            return ""
        with os.fdopen(os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)) as handle:
            info = os.fstat(handle.fileno())
            if info.st_uid != os.getuid() or info.st_mode != stat.S_IFREG | 0o600 or info.st_nlink != 1:
                return ""
            return json.load(handle)["credentials"]["server.operator"] if operator else handle.read(257)
    except (OSError, ValueError, KeyError):
        return ""


def open_service(url, token):
    parts = urlsplit(url)
    if not parts.hostname or parts.username or parts.password or parts.fragment or parts.query:
        raise ValueError("Enter a WebSocket endpoint, for example ws://127.0.0.1:7331/v1/ws.")
    try:
        local = ipaddress.ip_address(parts.hostname).is_loopback
    except ValueError:
        local = parts.hostname == "localhost"
    if parts.scheme != "wss" and not (parts.scheme == "ws" and local):
        raise ValueError("Use wss:// for a remote service or ws:// for localhost.")
    if not token or any(ord(c) < 32 or ord(c) == 127 for c in token):
        raise ValueError("Enter the bearer token configured for this service.")
    ws = websocket.create_connection(url, timeout=5, suppress_origin=True, redirect_limit=0,
                                     header=["Authorization: Bearer " + token])
    try:
        if ws.getstatus() != 101 or request(ws, "initialize", {}).get("protocolVersion") != 1:
            raise ValueError("The endpoint did not negotiate Xin protocol version 1.")
        return ws
    except Exception:
        ws.close()
        raise


class LocalHost:
    def __init__(self, configured=False):
        self.configured = configured
        root = Path(__file__).resolve().parent.parent
        rid = {"x86_64": "linux-x64", "aarch64": "linux-arm64"}.get(platform.machine())
        candidates = [root / "bin/Xin.Agent.AI"]
        if rid:
            candidates.append(root / f"src/Xin.Agent.AI/bin/Release/net10.0/{rid}/publish/Xin.Agent.AI")
        self.binary = next((path for path in candidates if os.access(path, os.X_OK)), None)
        self.state = Path(os.getenv("XDG_STATE_HOME") or Path.home() / ".local/state") / "xin-agent" / ("tui-configured" if configured else "tui-fixture")
        self.process = None
        self.url = self.token = self.operator_token = ""

    def start(self):
        if self.process and self.process.poll() is None:
            return self.url, self.token
        self.state.mkdir(parents=True, exist_ok=True, mode=0o700)
        if self.state.stat().st_mode & 0o077:
            raise ValueError(f"Demo state must be private (0700): {self.state}")
        with socket.socket() as listener:
            listener.bind(("127.0.0.1", 0))
            port = listener.getsockname()[1]
        self.token = secrets.token_hex(32)
        self.operator_token = secrets.token_hex(32)
        self.url = f"ws://127.0.0.1:{port}/v1/ws"
        env = {k: os.environ[k] for k in ("PATH", "HOME", "LANG", "DOTNET_ROOT") if k in os.environ}
        env.update(XIN_EXAMPLE_WORKFLOWS="1", XIN_STATE=str(self.state), XIN_PORT=str(port), XIN_RUNNER_TOKEN=self.token,
                   XIN_OPERATOR_TOKEN=self.operator_token, XIN_PROVIDER="fixture")
        if self.configured:
            # The launched host resolves operator-configured secret references in its own environment.
            env = os.environ.copy() | dict(XIN_EXAMPLE_WORKFLOWS=os.getenv("XIN_EXAMPLE_WORKFLOWS", "0"), XIN_STATE=str(self.state), XIN_PORT=str(port),
                    XIN_RUNNER_TOKEN=self.token, XIN_OPERATOR_TOKEN=self.operator_token,
                    XIN_WORKSPACE_TOOLS="read", XIN_PROVIDER=os.getenv("XIN_PROVIDER") or
                    ("fixture" if os.getenv("XIN_MODEL_PROFILES") else "openai"))
            for name in ("XIN_MODEL_PROFILES", "XIN_LIMITS", "XIN_WORKFLOWS", "XIN_SKILLS",
                         "XIN_COMMANDS", "XIN_EXTERNAL_CONTRACT", "XIN_PROFILES"):
                if env.get(name):
                    env[name] = str(Path(env[name]).expanduser().resolve())
        with (self.state / "service.log").open("w") as log:
            self.process = subprocess.Popen([self.binary], cwd=self.state, env=env,
                                            stdin=subprocess.DEVNULL, stdout=log, stderr=log)
        for _ in range(120):
            if self.process.poll() is not None:
                raise ValueError(f"Service failed to start. See {self.state / 'service.log'}")
            try:
                probe = open_service(self.url, self.token)
                probe.close()
                return self.url, self.token
            except (OSError, websocket.WebSocketException):
                time.sleep(.1)
        self.stop()
        raise ValueError(f"Service startup timed out. See {self.state / 'service.log'}")

    def stop(self):
        if self.process and self.process.poll() is None:
            self.process.terminate()
            try:
                self.process.wait(timeout=10)
            except subprocess.TimeoutExpired:
                self.process.kill()
                self.process.wait()


class NewSession(ModalScreen):
    BINDINGS = [("escape", "dismiss", "Back")]

    def __init__(self, workflows):
        super().__init__()
        self.workflows = workflows

    def compose(self) -> ComposeResult:
        with Vertical(id="dialog"):
            yield Label("New session", classes="title")
            yield Label("Choose the workflow for this conversation.")
            yield Select([(w["name"], w["name"]) for w in self.workflows],
                         prompt="Choose workflow", id="workflow")
            yield Select([], prompt="Model profile", id="model")
            with Horizontal(classes="actions"):
                yield Button("Back", id="back")
                yield Button("Create session", id="create", variant="primary")

    def on_mount(self):
        self.query_one("#model").display = False

    def on_select_changed(self, event):
        if event.select.id == "workflow":
            workflow = next((w for w in self.workflows if w["name"] == event.value), {})
            profiles = workflow.get("modelProfiles", [])
            model = self.query_one("#model", Select)
            model.set_options([(Text(f"{p['provider']} / {p['model']}  ({p['id']})"), p["id"]) for p in profiles])
            model.display = bool(profiles)
            if profiles:
                model.value = next((p["id"] for p in profiles if p["id"] == "default"), profiles[0]["id"])

    def on_button_pressed(self, event):
        value = self.query_one(Select).value
        if event.button.id == "back":
            self.dismiss(None)
        elif isinstance(value, str):
            model = self.query_one("#model", Select)
            self.dismiss({"workflow": value, **({"modelProfile": model.value} if model.display and isinstance(model.value, str) else {})})
        else:
            self.query_one(Select).focus()
            self.notify("Choose a workflow first.")


class AttachFile(ModalScreen):
    BINDINGS = [("escape", "dismiss", "Back")]

    def compose(self) -> ComposeResult:
        with Vertical(id="dialog"):
            yield Label("Attach a file to this session", classes="title")
            yield Label("The selected model can read this file. Choose a UTF-8 text file up to 8 KiB.")
            yield Input(placeholder="Local file path", id="file-path")
            with Horizontal(classes="actions"):
                yield Button("Back", id="back")
                yield Button("Attach", id="upload", variant="primary")

    def on_button_pressed(self, event):
        if event.button.id == "back":
            self.dismiss(None)
            return
        path = Path(self.query_one("#file-path", Input).value).expanduser()
        try:
            if not path.is_file():
                raise ValueError("Choose a regular file.")
            with path.open("rb") as source:
                data = source.read(8193)
            if len(data) > 8192:
                raise ValueError("The file exceeds 8 KiB.")
            text = data.decode()
        except (OSError, ValueError) as error:
            self.notify(str(error), severity="error")
            return
        self.dismiss((path.name, text))


class Journal(ModalScreen):
    BINDINGS = [("escape", "dismiss", "Back")]

    def __init__(self, rpc, run):
        super().__init__()
        self.rpc, self.run = rpc, run
        self.first, self.last = 0, 0
        self.previous = []

    def compose(self):
        with VerticalScroll(id="dialog"):
            yield Label("Execution journal", classes="title")
            yield Static("", id="journal-page", markup=False)
            with Horizontal(classes="actions"):
                yield Button("Previous", id="previous")
                yield Button("Next", id="next")
                yield Button("Back", id="back")

    async def on_mount(self):
        await self.page(0)

    async def page(self, after):
        try:
            events = await self.rpc("execution/trace", runId=self.run, afterSequence=after)
        except (ValueError, OSError, websocket.WebSocketException):
            self.notify("Journal unavailable. Reconnect and reopen the journal.")
            return False
        self.first = after
        self.last = events[-1]["sequence"] if events else after
        self.query_one("#journal-page", Static).update(display_text("\n\n".join(
            f"{e['sequence']}  {e['occurredAt']}  {e['type']}\n{json.dumps(e.get('payload'), ensure_ascii=False)}" for e in events) or "No further journal entries."))
        self.query_one("#next").disabled = len(events) < 64
        self.query_one("#previous").disabled = after == 0
        self.query_one("#dialog").scroll_home(animate=False)
        return True

    async def on_button_pressed(self, event):
        if event.button.id == "next":
            cursor = self.first
            if await self.page(self.last):
                self.previous.append(cursor)
        elif event.button.id == "previous" and self.previous:
            if await self.page(self.previous[-1]):
                self.previous.pop()
        else:
            self.dismiss()


class ExecutionTree(ModalScreen):
    BINDINGS = [("escape", "dismiss", "Back")]

    def __init__(self, rpc, run):
        super().__init__()
        self.rpc, self.run = rpc, run
        self.loaded = set()

    def compose(self):
        with Vertical(id="dialog"):
            yield Label("Execution tree", classes="title")
            yield Tree("Workflow", self.run, id="execution-tree")
            yield Static("Expand a workflow to inspect its usage and child executions.", markup=False, id="tree-detail")
            yield Button("Back", id="tree-back")

    def on_mount(self):
        self.query_one(Tree).root.expand()
        self.query_one(Tree).focus()

    async def on_tree_node_expanded(self, event):
        node, rid = event.node, event.node.data
        if rid in self.loaded:
            return
        try:
            run = await self.rpc("run/get", runId=rid)
            direct = await self.rpc("usage/get", runId=rid, inclusive=False)
            total = await self.rpc("usage/get", runId=rid)
            children = await self.rpc("execution/children", runId=rid)
        except (ValueError, OSError, websocket.WebSocketException):
            self.query_one("#tree-detail").update("Execution details unavailable. Reconnect and reopen the activity view.")
            return
        self.loaded.add(rid)
        node.set_label(Text(display_text(f"{run['workflow']} · {run['state']}")))
        node.add_leaf(Text(f"Model calls: {direct['calls']} direct · {total['calls']} including children"))
        node.add_leaf(Text(f"Tokens including children: {total['reportedInput']} in · {total['reportedOutput']} out"))
        if run.get("reason"):
            node.add_leaf(Text(display_text(run["reason"])))
        for child in children:
            node.add(Text(display_text(f"{child['binding'].split('@')[0]} · {child['state']}")), child["child"])

    def on_button_pressed(self, event):
        self.dismiss()


def workflow_path(events):
    """Project observed work in start order, updating each occurrence on completion."""
    steps = []
    pending = {}
    for event in events:
        group, _, phase = event["type"].partition(".")
        data = event.get("payload") or {}
        if group in {"activity", "inference", "tool", "interaction"}:
            if phase in {"proposed", "intent"}:
                continue
            label = {"activity": event.get("activityId") or "Workflow activity",
                     "inference": "Model call", "tool": data.get("tool") or "Tool call",
                     "interaction": "User input"}[group]
            if group in {"tool","inference"} and event.get("activityId"): label="  ↳ "+label
            identity = (group, event.get("occurrenceId") or data.get("attemptId") or "")
            if group == "interaction":
                identity = (group, "")  # Each run has one pending gate at a time.
            if phase in {"started", "requested"}:
                step = [label, "running" if phase == "started" else "waiting"]
                steps.append(step)
                pending[identity] = step
            else:
                step = pending.get(identity)
                if step is None:
                    step = [label, phase]
                    steps.append(step)
                step[1] = phase
                if phase != "waiting":
                    pending.pop(identity, None)
        elif group == "block":
            label=data.get("title") or event.get("activityId") or "Block"
            if phase=="started": label+=f" · visit {data.get('number',1)}"
            if phase=="routed":
                label+=f" · {data.get('label','')} → {data.get('destination','')}"
            steps.append([label,phase])
        elif group == "execution" and phase != "annotated":
            steps.append(["Run", phase])
        elif group in {"external", "subworkflow"}:
            steps.append(["External task" if group == "external" else "Child workflow", phase])

    symbols = {"completed": ("✓", "green"), "resolved": ("✓", "green"), "running": ("●", "cyan"),
               "started": ("●", "cyan"), "waiting": ("◇", "yellow"), "suspended": ("◇", "yellow"),
               "failed": ("×", "red"), "uncertain": ("?", "yellow"), "cancelled": ("×", "yellow")}
    diagram = Text()
    if events and events[0]["sequence"] > 1:
        diagram.append("… Earlier activity\n", style="dim")
    for index, (label, phase) in enumerate(steps):
        if index:
            diagram.append("\n │\n", style="dim")
        symbol, color = symbols.get(phase, ("○", "cyan"))
        diagram.append(f" {symbol} ", style=f"bold {color}")
        diagram.append(display_text(label), style="bold")
        diagram.append("  " + phase.replace("_", " "), style=color)
    return diagram or Text("Waiting for activity…", style="dim")


class XinApp(App):
    TITLE = "Xin Agent"
    drawer_fraction = reactive(0.0)
    BINDINGS = [("f4", "activity", "Activity"), ("f6", "manage", "Workflows"), ("ctrl+n", "new_session", "New session"), ("ctrl+r", "reload", "Refresh"),
                ("f2", "session_settings", "Session"), ("ctrl+a", "archives", "Archives"), ("ctrl+q", "quit", "Quit")]
    CSS = """
    Screen { background: $surface; }
    #setup { padding: 1 2; align-horizontal: center; }
    #form, #dialog { width: 68; max-width: 100%; height: auto; padding: 1 2; border: round $primary; background: $panel; }
    #form Input, #dialog Select { margin-bottom: 1; }
    .title { text-style: bold; color: $accent; margin-bottom: 1; }
    .muted { color: $text-muted; }
    #workspace { height: 1fr; layers: base drawer; overflow: hidden; }
    #sidebar { width: 30%; min-width: 20; border-right: solid $primary; padding: 0 1; }
    #detail { width: 1fr; padding: 0 1; }
    .section { height: 1; color: $accent; text-style: bold; }
    #sessions { height: 2fr; }
    #runs { height: 1fr; }
    #run-bar, #drawer-bar { height: 1; }
    #heading, #drawer-title { width: 1fr; }
    .compact { height: 1; min-width: 0; width: auto; border: none; padding: 0 1; }
    #drawer { layer: drawer; dock: right; width: 44; max-width: 90%; height: 1fr;
        background: $panel; border-left: thick $accent; padding: 0 1; }
    #flow-scroll { height: 1fr; margin-top: 1; }
    #usage { height: auto; color: $text-muted; margin: 1 0; }
    #output { height: 1fr; border: round $primary; padding: 0 1; }
    #execution-tree { height: 14; max-height: 50vh; }
    #events { height: 1fr; min-height: 2; color: $text-muted; }
    .actions { height: auto; }
    .actions Button { min-width: 8; margin-right: 1; }
    #entry-choice, #prompt, #choice, #answer, #operator { width: 1fr; }
    #entry-choice, #choice, #answer, #operator, #reply { display: none; }
    #status { height: auto; max-height: 3; padding: 0 1; background: $panel; color: $warning; }
    NewSession { align: center middle; }
    #dialog { max-height: 95%; }
    """
    def __init__(self):
        super().__init__()
        self.fixture = LocalHost()
        self.configured_host = LocalHost(configured=True)
        self.rpc_lock = asyncio.Lock()
        self.ws = None
        self.workflows = []
        self.session_id = self.run_id = None
        self.runs = []
        self.cursor = 0
        self.recent_events = deque(maxlen=160)
        self.drawer_open = self.raw_events = False
        self.active_run = False
        self.pending_submit = None
        self.decision = None
        self.operator_answer = None
        self.archived = False
        self.reconnect_at = 0
        self.reconnect_delay = 1
        self.endpoint = ""
        self.authorizing_entry = False
        self.admin_ws = None
        self.preview = None
        self.entry_signature = None
        self.admin_lock = asyncio.Lock()

    def compose(self) -> ComposeResult:
        yield Header()
        with VerticalScroll(id="setup"):
            with Vertical(id="form"):
                yield Label("Connect to Xin Agent", classes="title")
                yield Label("Connect to your local service, or enter a remote wss:// address and runner token.", classes="muted")
                yield Label("WebSocket endpoint")
                yield Input(installed_url(), id="url")
                yield Label("Runner token · optional for the local installation")
                yield Input(os.getenv("XIN_RUNNER_TOKEN", ""), password=True, id="token")
                with Horizontal(classes="actions"):
                    yield Button("Connect", variant="primary", id="connect")
                    if self.fixture.binary:
                        yield Button("Start offline demo", id="demo")
                if self.configured_host.binary and (os.getenv("XIN_MODEL_PROFILES") or os.getenv("XIN_MODEL")):
                    yield Button("Start configured host", id="configured")
                if self.fixture.binary:
                    yield Label("The demo runs locally and remembers your sessions.", classes="muted")
        with Horizontal(id="workspace"):
            with Vertical(id="sidebar"):
                yield Label("Sessions", classes="section")
                yield OptionList(id="sessions")
                yield Button("New session", id="new")
                yield Label("Runs in session", classes="section")
                yield OptionList(id="runs")
                yield Button("Attach file", id="attach")
                yield Button("Connection", id="connection")
            with Vertical(id="detail"):
                with Horizontal(id="run-bar"):
                    yield Static("Choose a session", markup=False, id="heading", classes="section")
                    yield Button("Workflows", id="manage", classes="compact")
                    yield Button("Activity ›", id="activity", classes="compact")
                with VerticalScroll(id="output"):
                    yield Static("", markup=False, id="history")
                    yield Static("", markup=False, id="result")
                with Horizontal(classes="actions"):
                    yield Input(placeholder="Message this session", id="prompt", max_length=8192)
                    yield Select([],prompt="Choose a response",id="entry-choice")
                    yield Button("Send", variant="primary", id="send")
                    yield Select([], prompt="Choose a response", id="choice")
                    yield Input(placeholder="Your answer", id="answer", max_length=2048)
                    yield Input(placeholder="Operator token", password=True, id="operator")
                    yield Button("Reply", variant="primary", id="reply")
                    yield Button("Cancel run", id="cancel")
            with Vertical(id="drawer"):
                with Horizontal(id="drawer-bar"):
                    yield Label("Workflow activity", id="drawer-title", classes="section")
                    yield Button("Close ×", id="close-activity", classes="compact")
                yield Static("", id="usage", markup=False)
                with VerticalScroll(id="flow-scroll"):
                    yield Static("Select a run to see its activity.", id="flow", markup=False)
                yield Log(max_lines=160, id="events")
                yield Button("Child executions and usage", id="children", classes="compact")
                yield Button("Block outputs",id="inspect-blocks",classes="compact")
                yield Button("Full journal", id="journal", classes="compact")
                yield Button("Show event log", id="view-events", classes="compact")
        yield Static("", id="status", markup=False)
        yield Footer()

    def on_mount(self):
        self.query_one("#drawer").display = self.query_one("#events").display = False
        self.query_one("#workspace").display = False
        self.query_one("#cancel").display = False
        self.set_interval(1, self.schedule_tick)
        self.query_one("#connect" if self.query_one("#token", Input).value else "#token").focus()

    def watch_drawer_fraction(self, fraction):
        if self.is_mounted:
            drawer = self.query_one("#drawer")
            drawer.styles.offset = (f"{100 * (1 - fraction):.4f}%", 0)

    def action_activity(self):
        if not self.ws or len(self.screen_stack) != 1:
            return
        drawer = self.query_one("#drawer")
        self.drawer_open = not self.drawer_open
        if self.drawer_open:
            drawer.display = True
            self.watch_drawer_fraction(self.drawer_fraction)
            self.query_one("#close-activity").focus()
            if self.run_id:
                self.call_later(self.guarded, lambda: self.show_run(self.run_id))
            self.query_one("#flow-scroll", VerticalScroll).scroll_end(animate=False)
        else:
            self.query_one("#activity").focus()

        def finished():
            drawer.display = self.drawer_open

        self.animate("drawer_fraction", float(self.drawer_open), duration=.18,
                     easing="out_cubic", on_complete=finished)

    def update_flow(self):
        flow = self.query_one("#flow", Static)
        flow.update(workflow_path(self.recent_events) if self.run_id else "Select a run to see its activity.")

    def status(self, text):
        self.query_one("#status", Static).update(display_text(text))

    async def rpc(self, method, **params):
        if self.preview:
            async with self.admin_lock:
                return await asyncio.to_thread(request,self.admin_ws,method,params)
        async with self.rpc_lock:
            return await asyncio.to_thread(request, self.ws, method, params)

    async def unlock_editor(self,token):
        if self.admin_ws: return
        try:
            socket = await asyncio.to_thread(open_service,self.endpoint,token)
        except websocket.WebSocketException as e:
            raise ValueError("Operator authentication failed. Check the credential for this service.") from e
        try: await asyncio.to_thread(request,socket,"workflow/manage/list",{})
        except Exception:
            socket.close()
            raise
        self.admin_ws=socket

    async def manage_rpc(self,action,**params):
        async with self.admin_lock:
            if not self.admin_ws: raise ValueError("Enter the operator credential first.")
            try:
                return await asyncio.to_thread(request,self.admin_ws,("models/list" if action == "models" else "workflow/manage/"+action),params)
            except (websocket.WebSocketException,OSError) as e:
                self.admin_ws.close()
                self.admin_ws=None
                raise ValueError("Operator connection closed. Reconnect to continue editing.") from e

    async def action_manage(self):
        if not self.ws or len(self.screen_stack)!=1: return
        if self.preview:
            self.preview=None
            self.run_id=self.session_id=None
            self.query_one("#manage",Button).label="Workflows"
            await self.refresh_sessions()
            return
        if not self.admin_ws and self.local_operator():
            await self.unlock_editor(self.local_operator())
        self.push_screen(WorkflowEditor(self.manage_rpc,bool(self.admin_ws)),self.finish_management)

    async def finish_management(self,session):
        if session:
            self.preview=session["sessionId"]
            self.run_id=self.session_id=None
            self.query_one("#manage",Button).label="End draft test"
            await self.refresh_sessions(self.preview)
            self.status("Draft run · real model and tool permissions")
        else:
            self.workflows=await self.rpc("workflow/list")


    async def disconnect(self):
        self.set_decision(None)
        self.preview=None
        if self.admin_ws:
            self.admin_ws.close()
            self.admin_ws=None
        if self.ws:
            await asyncio.to_thread(self.ws.close)
            self.ws = None
        self.query_one("#workspace").display = False
        self.query_one("#setup").display = True
        self.query_one("#connect").focus()

    async def guarded(self, action):
        try:
            await action()
        except websocket.WebSocketBadStatusException as exc:
            self.reconnect_at = 0
            self.status(f"Connection refused (HTTP {exc.status_code}). Check the service port and token.")
        except (OSError, websocket.WebSocketException, ConnectionError):
            if not self.is_running:
                return
            established = self.ws is not None or self.reconnect_at != 0
            await self.disconnect()
            if established:
                self.reconnect_at = time.monotonic() + self.reconnect_delay
                self.reconnect_delay = min(30, self.reconnect_delay * 2)
            self.status("Connection lost. Reconnecting…" if established else "Service unavailable. Check xin-agent status locally, or verify the remote address.")
        except ValueError as exc:
            self.status(str(exc))

    async def connect(self):
        url = self.query_one("#url", Input).value.strip()
        token = self.query_one("#token", Input).value.strip() or local_credential(url)
        self.status("Connecting…")
        if self.ws:
            return
        self.ws = await asyncio.to_thread(open_service, url, token)
        if url != self.endpoint:
            self.run_id = self.session_id = None
            self.pending_submit = None
        self.endpoint = url
        self.reconnect_at = 0
        self.reconnect_delay = 1
        self.workflows = await self.rpc("workflow/list")
        self.has_transcript = not self.workflows or any("modelProfiles" in w for w in self.workflows)
        self.query_one("#setup").display = False
        self.query_one("#workspace").display = True
        self.status(f"Connected to {url}")
        await self.refresh_sessions()
        self.query_one("#sessions" if self.session_id else "#new").focus()

    @staticmethod
    def populate(widget, entries, selected):
        widget.clear_options()
        widget.add_options([Option(Text(display_text(label)), id=ident) for ident, label in entries])
        if selected:
            widget.highlighted = widget.get_option_index(selected)

    async def refresh_sessions(self, preferred=None):
        sessions = await self.rpc("session/list", **({"archived": True} if self.archived else {}))
        if self.preview: sessions=[s for s in sessions if s["sessionId"]==self.preview]
        self.runs = await self.rpc("run/list")
        self.sessions = {s["sessionId"]: s for s in sessions}
        ids = set(self.sessions)
        selected = preferred or self.session_id
        if selected not in ids:
            selected = sessions[0]["sessionId"] if sessions else None
        recent = {}
        for run in self.runs:
            recent.setdefault(run["sessionId"], run)
        def label(session):
            run = recent.get(session["sessionId"], {})
            date = run.get("createdAt", "")[:16].replace("T", " ")
            return display_text((session.get("title") or session["workflow"]) + ("  ·  " + date if date else "  ·  New"))
        self.populate(self.query_one("#sessions", OptionList),
                      [(s["sessionId"], label(s)) for s in sessions], selected)
        await self.show_session(selected)

    async def show_session(self, sid):
        if self.session_id != sid:
            self.authorizing_entry=False
            self.query_one("#operator",Input).value=""
            self.query_one("#prompt", Input).value = ""
        self.session_id = sid
        session=self.sessions.get(sid) or {}
        self.query_one("#attach").display=session.get("workspace",session.get("workflow")=="workspace-agent")
        self.entry=session.get("entry")
        if not self.decision: self.launch_composer()
        self.turns = await self.rpc("session/transcript", sessionId=sid) if sid and self.has_transcript else []
        self.query_one("#prompt").disabled = self.query_one("#send").disabled = not sid
        items = [r for r in self.runs if r["sessionId"] == sid] if sid else []
        known = {r["runId"] for r in items}
        items.extend(t for t in reversed(self.turns) if t["runId"] not in known)
        selected = self.run_id if any(r["runId"] == self.run_id for r in items) else None
        if items and not selected:
            selected = items[0]["runId"]
        self.populate(self.query_one("#runs", OptionList),
                      [(r["runId"], f"{r['state']}  {r.get('createdAt', '')[11:19]}") for r in items], selected)
        await self.show_run(selected)

    def render_history(self, rid):
        if rid and not any(t["runId"] == rid for t in self.turns):
            self.query_one("#history", Static).update("")
            return
        lines = []
        for turn in self.turns:
            if turn["prompt"]: lines.append("You  ·  " + turn["prompt"])
            for q in turn.get("questions",[]):
                lines.extend((q["question"], "You  ·  "+q["answer"]))
            if turn["runId"] == rid:
                break
            lines.append("Agent  ·  " + (turn["result"] or turn["state"]))
        self.query_one("#history", Static).update(display_text("\n\n".join(lines)))

    async def show_run(self, rid):
        if rid != self.run_id or not rid:
            self.cursor = 0
            self.recent_events.clear()
            self.query_one("#events", Log).clear()
            self.query_one("#flow-scroll", VerticalScroll).scroll_home(animate=False)
        self.run_id = rid
        self.active_run = False
        profile = (self.sessions.get(self.session_id) or {}).get("modelProfile")
        model = f"  ·  {profile['provider']}/{profile['model']}" if profile else ""
        self.render_history(rid)
        self.query_one("#usage", Static).update(f"Run {rid[:8]}" if rid else "")
        if not rid:
            self.update_flow()
            self.set_decision(None)
            self.query_one("#cancel").display = False
            self.query_one("#heading", Static).update(display_text((self.sessions.get(self.session_id, {}).get("title") or self.sessions.get(self.session_id, {}).get("workflow", "Session")) + model) if self.session_id else "Sessions")
            self.query_one("#result", Static).update(display_text(self.entry["text"] or self.entry["title"]) if self.entry else "Send the first message." if self.session_id else "Create a session to choose a workflow and send a message.")
            return
        run = await self.rpc("run/get", runId=rid)
        self.query_one("#heading", Static).update(f"{run['workflow']}  ·  {run['state']}{model}")
        result = run.get("result") or run.get("reason") or ""
        if run["state"] in ("suspended", "running"):
            pending = await self.rpc("interaction/list", runId=rid)
            questions=[i for i in pending if i["state"]=="pending"]
            decision=next((i for i in questions if i["authority"]!="operator" or self.local_operator() or self.admin_ws),questions[0] if questions else None)
            self.set_decision(decision)
            if decision:
                requesting = run if decision["runId"] == rid else await self.rpc("run/get", runId=decision["runId"])
                result = "\n".join(filter(None, [f"Waiting for input · {requesting['workflow']}", f"{len(questions)} pending requests" if len(questions)>1 else "", f"{decision['title']}  ({decision['authority']})",
                                                  decision["description"], decision.get("operation"), "Expires " + decision["expiresAt"] if decision.get("expiresAt") else ""]))
        else:
            self.set_decision(None)
        running = run["state"] in {"queued", "running", "resuming", "suspended", "cancelling"}
        self.query_one("#cancel").display = running
        hints = {
            "provider_access_denied": "Check the server credential and its project permissions.",
            "provider_model_unavailable": "Check the model ID and project access.",
            "provider_rate_limited": "Check the project's quota and rate limits.",
            "provider_request_rejected": "Check the selected model's tool and completion settings.",
            "provider_timeout": "Check provider availability and the server deadline.",
            "context_limit": "Start a new session and include a short summary of the work so far.",
            "session_limit": "Start a new session with a short summary.",
            "provider_call_limit": "This turn used its provider call allowance. Narrow the task or raise the workflow call limit.",
            "input_budget_limit": "The next call exceeds the remaining input reservation. Review profile and cumulative input limits.",
            "output_budget_limit": "The next call exceeds the remaining output reservation. Review profile and cumulative output limits.",
            "incomplete_completion": "The provider stopped at a completion limit or content filter. Inspect the trace before retrying.",
            "result_limit": "Ask for a shorter answer. The workflow result is limited to 8192 characters.",
            "budget_exhausted": "Review the run's call and token allowances.",
            "model_profile_changed": "Start a new session using the updated profile.",
        }
        if run.get("reason") in hints:
            result += "\n" + hints[run["reason"]]
        empty = "Waiting for the workflow result…" if running else f"Run {run['state']} with no result."
        rendered = display_text(result or empty)
        if run["state"] == "completed" and result:
            if result.lstrip().startswith(("{", "[")):
                try:
                    rendered = display_text(json.dumps(json.loads(result), indent=2, ensure_ascii=False))
                except (ValueError, RecursionError):
                    pass
            elif any(line.startswith(("```", "# ", "## ")) for line in result.splitlines()):
                rendered = Markdown(rendered, hyperlinks=False)
        self.query_one("#result", Static).update(rendered)
        events = await self.rpc("execution/trace", runId=rid, afterSequence=self.cursor)
        for event in events:
            self.recent_events.append(event)
            detail = (event.get("payload") or {}).get("tool") or event.get("activityId") or ""
            self.query_one("#events", Log).write_line(display_text(f"{event['sequence']:>3}  {event['type']}  {detail}"))
            self.cursor = event["sequence"]
        if profile or self.drawer_open:
            usage = await self.rpc("usage/get", runId=rid)
            terminal = next((e for e in reversed(self.recent_events) if e["type"] == "execution." + run["state"]), None)
            duration = ""
            if terminal and not running and run.get("createdAt") and terminal.get("occurredAt"):
                start = datetime.fromisoformat(run["createdAt"].replace("Z", "+00:00"))
                end = datetime.fromisoformat(terminal["occurredAt"].replace("Z", "+00:00"))
                duration = f" · {(end - start).total_seconds():.1f} s"
            self.query_one("#usage", Static).update(
                f"{run['workflow']} · {run['state']}{duration}\n{usage['calls']} model call{'s' if usage['calls'] != 1 else ''} including children"
                f" · {usage['reportedInput']} in / {usage['reportedOutput']} out tokens")
        if events:
            graph = self.query_one("#flow-scroll", VerticalScroll)
            follow = graph.scroll_y >= graph.max_scroll_y
            self.update_flow()
            if self.drawer_open and follow:
                graph.scroll_end(animate=False)
            if self.has_transcript:
                self.turns = await self.rpc("session/transcript", sessionId=self.session_id)
                self.render_history(rid)
            self.query_one("#output", VerticalScroll).scroll_end(animate=False)
        self.active_run = running or len(events) == 64
        self.query_one("#runs", OptionList).replace_option_prompt(rid, Text(f"{run['state']}  {run.get('createdAt', '')[11:19]}"))
        for r in self.runs:
            if r["runId"] == rid:
                r["state"] = run["state"]

    async def action_session_settings(self):
        if not self.session_id or len(self.screen_stack) != 1:
            return
        session = self.sessions[self.session_id]
        fields = [dict(name="title", label="Conversation title", type="String", minimum=1, maximum=96),
                  dict(name="archived", label="Archive this session", type="Boolean")]
        async def apply(result):
            if result is None:
                return
            async def update():
                if result["title"] != (session.get("title") or session["workflow"]):
                    await self.rpc("session/rename", sessionId=session["sessionId"], title=result["title"])
                if result["archived"] != session.get("archived", False):
                    await self.rpc("session/archive", sessionId=session["sessionId"], archived=result["archived"])
                await self.refresh_sessions()
            await self.guarded(update)
        self.push_screen(Properties("Session settings", fields, {"title": session.get("title") or session["workflow"],
                                                                 "archived": session.get("archived", False)}), apply)

    async def action_archives(self):
        if self.ws and not self.preview and len(self.screen_stack) == 1:
            self.archived = not self.archived
            await self.guarded(self.refresh_sessions)
            self.status("Archived sessions · Ctrl+A returns to active sessions" if self.archived else "Active sessions")

    def schedule_tick(self):
        if self.reconnect_at and time.monotonic() >= self.reconnect_at and not self.ws and len(self.screen_stack) == 1:
            if self.query_one("#url", Input).value.strip() != self.endpoint:
                self.reconnect_at = 0
            else:
                self.reconnect_at = float("inf")
                self.call_later(self.guarded, self.connect)
                return
        if self.is_running and self.ws and self.active_run and len(self.screen_stack)==1 and not getattr(self,"tick_queued",False):
            self.tick_queued=self.call_later(self.tick)

    async def tick(self):
        self.tick_queued=False
        if self.is_running and self.ws and self.active_run and len(self.screen_stack) == 1:
            try:
                await self.guarded(lambda: self.show_run(self.run_id))
            except NoMatches:
                # Textual can unmount the screen while the final RPC reply is in flight.
                if self.is_running:
                    raise

    async def send(self):
        field = self.query_one("#prompt", Input)
        prompt = field.value
        entry=getattr(self,"entry",None)
        kind=entry["kind"] if entry else "Text input"
        if kind in {"Choice","Confirmation"}:
            prompt=self.query_one("#entry-choice",Select).value
            if not isinstance(prompt,str): return
        start=kind not in {"Text input","Choice","Confirmation"}
        if self.decision or not self.session_id or (not start and not prompt.strip()):
            return
        identity = (self.endpoint, self.session_id, prompt)
        if not self.pending_submit or self.pending_submit[0] != identity:
            self.pending_submit = (identity, uuid.uuid4().hex)
        params=dict(sessionId=self.session_id,idempotencyKey=self.pending_submit[1])
        if not start: params["input"]={"prompt":prompt}
        if kind=="Confirmation" and not self.preview:
            if not self.admin_ws and self.local_operator(): await self.unlock_editor(self.local_operator())
            if not self.admin_ws:
                self.authorizing_entry=True
                self.show_composer("operator")
                self.status("Enter the operator token to authorize the selected response.")
                return
            async with self.admin_lock:
                run=await asyncio.to_thread(request,self.admin_ws,"run/authorize-entry",params)
        else: run=await self.rpc("run/submit",**params)
        self.pending_submit = None
        field.value = ""
        self.query_one("#entry-choice",Select).value=Select.NULL
        self.run_id = None
        self.runs.insert(0, run)
        await self.show_session(self.session_id)
        self.status(f"Submitted run {run['runId'][:8]}")

    async def action_new_session(self):
        if self.ws and not self.preview and len(self.screen_stack) == 1:
            self.workflows=await self.rpc("workflow/list")
            if not self.workflows:
                self.status("No published workflows. Open Workflows (F6) to create and publish one.")
                return
            self.push_screen(NewSession(self.workflows), self.create_session)

    async def create_session(self, workflow):
        if workflow:
            async def create():
                session = await self.rpc("session/start", **workflow)
                await self.refresh_sessions(session["sessionId"])
                for name in ("prompt","entry-choice","send"):
                    field=self.query_one("#"+name)
                    if field.display:
                        field.focus()
                        break
            await self.guarded(create)

    async def attach(self, attachment):
        if attachment:
            async def upload():
                name, text = attachment
                await self.rpc("session/attach", sessionId=self.session_id, name=name, text=text)
                self.status(f"Attached {name}. Ask the agent to read it.")
                self.query_one("#prompt").focus()
            await self.guarded(upload)

    def local_operator(self):
        if os.getenv("XIN_LOCAL_EDITOR") == "1" and self.endpoint == installed_url():
            return local_credential(self.endpoint, operator=True)
        return next((host.operator_token for host in (self.fixture, self.configured_host) if host.url == self.endpoint), "")

    def set_decision(self, decision):
        if self.decision == decision:
            return
        self.decision = decision
        self.operator_answer = None
        self.query_one("#operator", Input).value = ""
        self.query_one("#answer", Input).value = ""
        choices = decision["options"] if decision else []
        self.query_one("#choice", Select).set_options([(Text(display_text(v)), v) for v in choices])
        if decision: self.show_composer("choice" if choices else "answer")
        else: self.launch_composer()

    def launch_composer(self):
        entry=getattr(self,"entry",None) or {}
        kind=entry.get("kind","Text input")
        control="entry-choice" if kind in {"Choice","Confirmation"} else "prompt" if kind=="Text input" else "start"
        widget=self.query_one("#entry-choice",Select)
        signature=(self.session_id,entry.get("title"),tuple(o["label"] for o in entry.get("options",[])))
        if signature!=self.entry_signature:
            widget.set_options([(Text(display_text(label)),label) for label in signature[-1]])
            self.entry_signature=signature
        self.query_one("#prompt",Input).placeholder=entry.get("text") or "Message this session"
        self.query_one("#send",Button).label="Send" if control=="prompt" else "Start"
        self.show_composer(control)

    def show_composer(self, control):
        editing = self.focused and self.focused.id in {"prompt", "answer", "choice", "operator", "reply", "send"}
        for name in ("prompt", "answer", "choice", "operator","entry-choice"):
            self.query_one("#" + name).display = name == control
        launching=control in {"prompt","entry-choice","start"}
        self.query_one("#send").display = launching
        reply = self.query_one("#reply", Button)
        reply.display = not launching
        reply.label = "Authorize" if control == "operator" else "Reply"
        if editing:
            self.query_one("#send" if control=="start" else "#" + control).focus()

    async def submit_reply(self):
        decision = self.decision
        if not decision and self.authorizing_entry:
            field=self.query_one("#operator",Input)
            token=field.value
            field.value=""
            async def authorize():
                await self.unlock_editor(token)
                self.authorizing_entry=False
                self.launch_composer()
                await self.send()
            await self.guarded(authorize)
            return
        if not decision:
            return
        token = self.local_operator()
        if self.operator_answer is None:
            value = (self.query_one("#choice", Select).value if decision["options"]
                     else self.query_one("#answer", Input).value)
            if not isinstance(value, str) or not value.strip():
                self.notify("Enter or select a response.")
                return
            answer = {"answer": value} if decision["kind"] == "structured" else value
            if decision["authority"] == "operator" and not token and not self.admin_ws:
                self.operator_answer = answer
                self.show_composer("operator")
                self.status(f"Authorizing ‘{value}’. Enter the service operator token.")
                return
        else:
            answer = self.operator_answer
            field = self.query_one("#operator", Input)
            token = field.value.strip()
            if not token:
                self.notify("Enter the operator token to respond.")
                return
            field.value = ""
        identity = (self.endpoint, decision["interactionId"], decision["revision"], answer)
        if not getattr(self, "pending_response", None) or self.pending_response[0] != identity:
            self.pending_response = (identity, uuid.uuid4().hex)
        params = dict(interactionId=decision["interactionId"], expectedRevision=decision["revision"],
                      response=answer, idempotencyKey=self.pending_response[1])

        async def respond():
            if decision["authority"]=="operator" and self.admin_ws:
                async with self.admin_lock:
                    await asyncio.to_thread(request,self.admin_ws,"interaction/respond",params)
            elif decision["authority"] == "operator":
                def as_operator():
                    ws = open_service(self.endpoint, token)
                    try:
                        return request(ws, "interaction/respond", params)
                    finally:
                        ws.close()
                await asyncio.to_thread(as_operator)
            else:
                await self.rpc("interaction/respond", **params)
            self.pending_response = None
            self.status("Response recorded.")
            await self.show_run(self.run_id)
        await self.guarded(respond)

    async def action_reload(self):
        if self.ws and len(self.screen_stack) == 1:
            await self.guarded(self.refresh_sessions)

    async def on_option_list_option_selected(self, event):
        if event.option.id:
            if event.option_list.id == "sessions":
                await self.guarded(lambda: self.show_session(event.option.id))
            elif event.option_list.id=="runs":
                await self.guarded(lambda: self.show_run(event.option.id))

    async def on_button_pressed(self, event):
        if event.button.id in {"activity", "close-activity"}:
            self.action_activity()
        elif event.button.id == "inspect-blocks" and self.run_id:
            async def inspect():
                visits=await self.rpc("execution/blocks",runId=self.run_id)
                text="\n\n".join(f"{v['title']} · [{v['block']}] · visit {v['number']}\n{v['output'] if v['output'] is not None else 'No output recorded'}" for v in visits)
                self.push_screen(Review("Block outputs",text or "No authored block visits in this run."))
            await self.guarded(inspect)
        elif event.button.id == "journal" and self.run_id:
            self.push_screen(Journal(self.rpc, self.run_id))
        elif event.button.id == "children" and self.run_id:
            self.push_screen(ExecutionTree(self.rpc, self.run_id))
        elif event.button.id == "view-events":
            self.raw_events = not self.raw_events
            self.query_one("#events").display = self.raw_events
            self.query_one("#flow-scroll").display = not self.raw_events
            event.button.label = "Show workflow" if self.raw_events else "Show event log"
        elif event.button.id == "connect":
            await self.guarded(self.connect)
        elif event.button.id in {"demo", "configured"}:
            async def launch():
                host = self.configured_host if event.button.id == "configured" else self.fixture
                self.status("Starting local service…")
                url, token = await asyncio.to_thread(host.start)
                self.query_one("#url", Input).value = url
                self.query_one("#token", Input).value = token
                await self.connect()
            await self.guarded(launch)
        elif event.button.id == "manage":
            await self.guarded(self.action_manage)
        elif event.button.id == "new":
            await self.action_new_session()
        elif event.button.id == "send":
            await self.guarded(self.send)
        elif event.button.id == "attach":
            self.push_screen(AttachFile(), self.attach)
        elif event.button.id == "cancel" and self.run_id:
            async def cancel():
                await self.rpc("run/cancel", runId=self.run_id)
                await self.show_run(self.run_id)
            await self.guarded(cancel)
        elif event.button.id == "reply" and (self.decision or self.authorizing_entry):
            await self.submit_reply()
        elif event.button.id == "connection":
            await self.disconnect()
            self.status("Choose a service endpoint and its matching token.")

    async def on_input_submitted(self, event):
        if event.input.id == "prompt":
            await self.guarded(self.send)
        elif event.input.id in {"answer", "operator"} and event.input.display:
            await self.submit_reply()
        elif event.input.id in {"token", "url"}:
            await self.guarded(self.connect)

    def on_unmount(self):
        if self.admin_ws: self.admin_ws.close()
        if self.ws:
            self.ws.close()
        self.fixture.stop()
        self.configured_host.stop()


if __name__ == "__main__":
    XinApp().run()
