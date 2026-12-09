"""Exercise independent client profiles against one current and one previous server."""

import argparse
import asyncio
from contextlib import contextmanager
import os
from pathlib import Path
import secrets
import select
import socketserver
import threading
import socket
import ssl
import subprocess
import tempfile
import time
from unittest.mock import patch

from textual.widgets import Input, Static
import websocket

from tui_smoke import until
from client_terminal import measure
from connections import (
    Profiles,
    connection_error,
    endpoint,
    installed_url,
    local_credential,
    open_service,
)
from xin_transport import request
from xin_tui import XinApp


@contextmanager
def server(binary, root):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    url = endpoint(f"127.0.0.1:{port}")
    token = secrets.token_hex(32)
    root.mkdir()
    env = dict(
        HOME=str(root),
        PATH=os.environ["PATH"],
        XIN_STATE=str(root / "data"),
        XIN_PORT=str(port),
        XIN_RUNNER_TOKEN=token,
        XIN_OPERATOR_TOKEN=secrets.token_hex(32),
        XIN_EXAMPLE_WORKFLOWS="1",
    )

    def launch():
        with (root / "log").open("a") as log:
            return subprocess.Popen([binary], cwd=root, env=env, stdout=log, stderr=log)

    proc = launch()

    def restart():
        nonlocal proc
        proc.kill()
        proc.wait(15)
        proc = launch()

    try:
        for _ in range(120):
            try:
                ws = open_service(url, token)
                ws.close()
                break
            except (
                ConnectionRefusedError,
                websocket.WebSocketBadStatusException,
            ) as error:
                if (
                    isinstance(error, websocket.WebSocketBadStatusException)
                    and error.status_code != 503
                ):
                    raise
                assert proc.poll() is None
                time.sleep(0.1)
        else:
            raise AssertionError("Server failed readiness")
        yield url, token, restart
    finally:
        proc.terminate()
        proc.wait(15)


def tls_check(root, address, token, client):
    cert, key = root / "ca.pem", root / "tls-key.pem"
    subprocess.run(
        [
            "openssl",
            "req",
            "-x509",
            "-newkey",
            "rsa:2048",
            "-nodes",
            "-days",
            "1",
            "-keyout",
            str(key),
            "-out",
            str(cert),
            "-subj",
            "/CN=localhost",
            "-addext",
            "subjectAltName=DNS:localhost",
        ],
        check=True,
        capture_output=True,
    )
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(cert, key)

    class Forward(socketserver.BaseRequestHandler):
        def handle(self):
            try:
                with (
                    context.wrap_socket(self.request, server_side=True) as client,
                    socket.create_connection(
                        ("127.0.0.1", int(address.split(":")[-1].split("/")[0]))
                    ) as upstream,
                ):
                    while True:
                        ready, _, _ = select.select([client, upstream], [], [], 5)
                        if not ready:
                            return
                        for reader in ready:
                            data = reader.recv(65536)
                            if not data:
                                return
                            (upstream if reader is client else client).sendall(data)
            except (ssl.SSLError, ConnectionError):
                return

    with socketserver.ThreadingTCPServer(("127.0.0.1", 0), Forward) as proxy:
        thread = threading.Thread(target=proxy.serve_forever)
        thread.start()
        url = f"wss://localhost:{proxy.server_address[1]}"
        try:
            try:
                open_service(url, token)
            except ssl.SSLCertVerificationError:
                pass
            else:
                raise AssertionError("Untrusted server certificate accepted")
            with patch.dict(os.environ, SSL_CERT_FILE=str(cert)):
                ws = open_service(url, token)
                assert ws.capabilities["protocolVersion"] == 1
                ws.close()
                if client:
                    with patch.dict(
                        os.environ, XDG_CONFIG_HOME=str(root / "tls-client")
                    ):
                        Profiles().save("TLS test server", url, token)
                        assert "verified runner connection" in subprocess.check_output(
                            [client, "doctor"], text=True
                        )
        finally:
            proxy.shutdown()
            thread.join()


def security(store, root):
    for invalid in [
        "http://remote.example",
        "ws://remote.example",
        "https://user:secret@example.com",
        "https://example.com/?key=secret",
    ]:
        try:
            endpoint(invalid)
        except ValueError:
            pass
        else:
            raise AssertionError("Unsafe endpoint accepted")
    assert endpoint("marketing.example") == "wss://marketing.example/v1/ws"
    assert endpoint("https://marketing.example/rpc") == "wss://marketing.example/rpc"
    key = store.save("Office", "example.com", "private-token")
    profile = store.config()["connections"][key]
    assert store.token(profile) == "private-token"
    assert "private-token" not in (store.root / "config.toml").read_text()
    path = store.root / "auth.json"
    assert path.stat().st_mode & 0o777 == 0o600
    path.chmod(0o644)
    try:
        store.token(profile)
    except ValueError:
        pass
    else:
        raise AssertionError("Unsafe permissions accepted")
    path.chmod(0o600)
    actual = root / "auth"
    path.rename(actual)
    path.symlink_to(actual)
    try:
        store.token(profile)
    except OSError:
        pass
    else:
        raise AssertionError("Unsafe symlink accepted")
    path.unlink()
    actual.rename(path)
    store.save("Renamed", "different.example", key=key)
    assert not store.token(store.config()["connections"][key])
    store.remove(key)
    with patch("connections.websocket.create_connection") as create:
        sock = create.return_value
        sock.getstatus.return_value = 101
        with patch("connections.request", return_value={"protocolVersion": 2}):
            try:
                open_service("example.com", "token")
            except ValueError as error:
                assert "Incompatible" in str(error)
            else:
                raise AssertionError("Accepted protocol 2")
        assert (
            create.call_args.kwargs["sslopt"]["context"].verify_mode
            == ssl.CERT_REQUIRED
        )
        assert create.call_args.kwargs["sslopt"]["context"].check_hostname
        sock.close.assert_called_once()


async def offline_manager(store):
    app = XinApp(store=store, view="servers")
    async with app.run_test(size=(80, 24)) as pilot:
        app.query_one("#server-name", Input).value = "Marketing"
        app.query_one("#address", Input).value = "marketing.example"
        app.query_one("#runner", Input).value = "runner-secret"
        app.query_one("#save-server").press()
        await until(pilot, lambda: bool(store.config()["connections"]))
        key = store.config()["default_connection"]
        assert (
            store.config()["connections"][key]["endpoint"]
            == "wss://marketing.example/v1/ws"
        )
        assert not app.ws and not app.query_one("#runner", Input).value
        app.query_one("#server-name", Input).value = "Development"
        app.query_one("#save-server").press()
        await until(
            pilot, lambda: store.config()["connections"][key]["name"] == "Development"
        )
        app.query_one("#remove-server").press()
        await until(
            pilot,
            lambda: "again" in str(app.query_one("#server-message", Static).content),
        )
        assert store.config()["connections"]
        app.query_one("#remove-server").press()
        await until(pilot, lambda: not store.config()["connections"])
        assert not store.read("auth.json")


async def journey(store, root, first, previous, client):
    with (
        server(first, root / "first") as (a, runner, restart),
        server(previous, root / "previous") as (b, other, _),
    ):
        tls_check(root, a, runner, client)
        try:
            open_service(a, "incorrect")
        except websocket.WebSocketBadStatusException as error:
            assert "Authentication rejected" in connection_error(error)
        else:
            raise AssertionError("Wrong token accepted")
        # Exercise actual installed server endpoint discovery on a non-default port.
        directory = store.root.parent / "xin-agent"
        directory.mkdir(mode=0o700)
        port = a.split(":")[-1].split("/")[0]
        for name, data in (
            ("config.toml", f"[server]\nport={port}\n"),
            ("runner.token", runner),
        ):
            path = directory / name
            path.write_text(data)
            path.chmod(0o600)
        assert installed_url() == a and local_credential(a) == runner
        app = XinApp(store=store)
        async with app.run_test(size=(80, 24)) as pilot:
            assert app.query_one("#address", Input).value == a
            app.query_one("#test-server").press()
            await until(
                pilot,
                lambda: (
                    "Verified" in str(app.query_one("#server-message", Static).content)
                ),
            )
            app.query_one("#save-server").press()
            await until(pilot, lambda: bool(store.config()["connections"]))
        key = store.config()["default_connection"]
        key_b = store.save("Previous server", b, other)
        app = XinApp(store=store, profile=key)
        async with app.run_test(size=(100, 35)) as pilot:
            await until(pilot, lambda: app.ws and app.query_one("#workspace").display)
            assert app.admin_ws is None and not app.local_operator()
            await app.create_session({"workflow": "confirm"})
            sid = app.session_id
            app.query_one("#prompt", Input).value = "Approval requested"
            await app.send()
            await until(pilot, lambda: app.decision)
            rid = app.run_id
            restart()
            await app.guarded(app.refresh_sessions)
            await until(
                pilot,
                lambda: (
                    app.ws
                    and app.session_id == sid
                    and app.run_id == rid
                    and app.decision
                ),
            )
            assert app.cursor and len(await app.rpc("run/list")) == 1
            await pilot.press("f8")
        assert app.return_value == ("servers", key)
        saved = store.config()["connections"][key]
        assert saved["session"] == sid
        if client:
            assert "verified runner connection" in subprocess.check_output(
                [client, "doctor"], text=True
            )
            measure(client, "chat", b"Sessions")
        previous_app = XinApp(store=store, profile=key_b, view="workflows")
        async with previous_app.run_test(size=(80, 24)) as pilot:
            await until(pilot, lambda: len(previous_app.screen_stack) == 2)
            assert previous_app.ws and not previous_app.admin_ws
            assert (
                not previous_app.session_id
                and not previous_app.run_id
                and not previous_app.decision
            )
            assert not previous_app.recent_events and not previous_app.pending_submit
            assert not request(previous_app.ws, "session/list", {})
        if client:
            measure(client, "workflows", b"Manage workflows")
        again = XinApp(store=store, profile=key)
        async with again.run_test() as pilot:
            await until(pilot, lambda: again.session_id == sid and again.decision)
            assert again.run_id == rid
            again.ws.capabilities["features"].remove("workflow-authoring")
            await again.action_manage()
            assert len(again.screen_stack) == 1 and "unavailable" in str(
                again.query_one("#status", Static).content
            )


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("current", type=Path)
    parser.add_argument("previous", type=Path)
    parser.add_argument("--client", type=Path)
    args = parser.parse_args()
    with (
        tempfile.TemporaryDirectory() as temp,
        patch.dict(os.environ, {"XDG_CONFIG_HOME": temp}, clear=False),
    ):
        root = Path(temp)
        security(Profiles(), root)
        asyncio.run(offline_manager(Profiles()))
        asyncio.run(
            journey(
                Profiles(),
                root,
                args.current.resolve(),
                args.previous.resolve(),
                args.client,
            )
        )
    print(
        "Protected profiles, native servers, compatibility, reconnect and isolated switching passed."
    )
