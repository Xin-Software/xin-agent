"""Service launcher used only by integration tests."""

import os
from pathlib import Path
import platform
import secrets
import socket
import subprocess
import time
import websocket
from xin_tui import open_service, XinApp as Client


class LocalHost:
    def __init__(self, configured=False):
        self.configured = configured
        root = Path(__file__).resolve().parent.parent
        rid = {"x86_64": "linux-x64", "aarch64": "linux-arm64"}.get(platform.machine())
        candidates = [root / "bin/Xin.Agent.AI"]
        if rid:
            candidates.append(
                root
                / f"src/Xin.Agent.AI/bin/Release/net10.0/{rid}/publish/Xin.Agent.AI"
            )
        self.binary = next(
            (path for path in candidates if os.access(path, os.X_OK)), None
        )
        self.state = (
            Path(os.getenv("XDG_STATE_HOME") or Path.home() / ".local/state")
            / "xin-agent"
            / ("tui-configured" if configured else "tui-fixture")
        )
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
        env = {
            k: os.environ[k]
            for k in ("PATH", "HOME", "LANG", "DOTNET_ROOT")
            if k in os.environ
        }
        env.update(
            XIN_EXAMPLE_WORKFLOWS="1",
            XIN_STATE=str(self.state),
            XIN_PORT=str(port),
            XIN_RUNNER_TOKEN=self.token,
            XIN_OPERATOR_TOKEN=self.operator_token,
            XIN_PROVIDER="fixture",
        )
        if self.configured:
            # The launched host resolves operator-configured secret references in its own environment.
            env = os.environ.copy() | dict(
                XIN_EXAMPLE_WORKFLOWS=os.getenv("XIN_EXAMPLE_WORKFLOWS", "0"),
                XIN_STATE=str(self.state),
                XIN_PORT=str(port),
                XIN_RUNNER_TOKEN=self.token,
                XIN_OPERATOR_TOKEN=self.operator_token,
                XIN_WORKSPACE_TOOLS="read",
                XIN_PROVIDER=os.getenv("XIN_PROVIDER")
                or ("fixture" if os.getenv("XIN_MODEL_PROFILES") else "openai"),
            )
            for name in (
                "XIN_MODEL_PROFILES",
                "XIN_LIMITS",
                "XIN_WORKFLOWS",
                "XIN_SKILLS",
                "XIN_COMMANDS",
                "XIN_EXTERNAL_CONTRACT",
                "XIN_PROFILES",
            ):
                if env.get(name):
                    env[name] = str(Path(env[name]).expanduser().resolve())
        with (self.state / "service.log").open("w") as log:
            self.process = subprocess.Popen(
                [self.binary],
                cwd=self.state,
                env=env,
                stdin=subprocess.DEVNULL,
                stdout=log,
                stderr=log,
            )
        for _ in range(120):
            if self.process.poll() is not None:
                raise ValueError(
                    f"Service failed to start. See {self.state / 'service.log'}"
                )
            try:
                probe = open_service(self.url, self.token)
                probe.close()
                return self.url, self.token
            except (OSError, websocket.WebSocketException):
                time.sleep(0.1)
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


class XinApp(Client):
    def __init__(self):
        super().__init__(
            fixture=LocalHost(), configured_host=LocalHost(configured=True)
        )
