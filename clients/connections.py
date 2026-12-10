"""Negotiate public protocol connections for the server qualification probes."""
import ipaddress
from urllib.parse import urlsplit

import websocket

from xin_transport import request


def endpoint(value):
    value = value.strip()
    if (
        not value
        or not value.isprintable()
        or any(ord(c) <= 32 or ord(c) == 127 or c == "\\" for c in value)
    ):
        raise ValueError("Enter a server hostname or HTTPS address.")
    parts = urlsplit(value if "://" in value else "//" + value)
    host = parts.hostname
    if (
        not host
        or parts.username is not None
        or parts.password is not None
        or parts.fragment
        or parts.query
    ):
        raise ValueError(
            "Use a server address without embedded credentials, query or fragment."
        )
    _ = parts.port  # Reject malformed ports before opening the connection.
    try:
        local = ipaddress.ip_address(host).is_loopback
    except ValueError:
        local = host == "localhost"
    scheme = {"https": "wss", "http": "ws"}.get(
        parts.scheme, parts.scheme or ("ws" if local else "wss")
    )
    if scheme != "wss" and not (local and scheme == "ws"):
        raise ValueError("Remote connections require HTTPS or WSS.")
    path = parts.path if parts.path not in ("", "/") else "/v1/ws"
    return f"{scheme}://{parts.netloc}{path}"


def open_service(url, token):
    url = endpoint(url)
    if (
        not isinstance(token, str)
        or not token
        or not token.isascii()
        or any(ord(c) < 33 or ord(c) > 126 for c in token)
    ):
        raise ValueError(
            "Runner or operator credential required. Enter the token issued for this server."
        )
    ws = websocket.create_connection(
        url,
        timeout=5,
        suppress_origin=True,
        redirect_limit=0,
        header=["Authorization: Bearer " + token],
    )
    try:
        if ws.getstatus() != 101:
            raise ValueError(
                "Server redirected or refused the WebSocket connection. Check its address."
            )
        try:
            capabilities = request(ws, "initialize", {"protocolVersion": 1})
        except ValueError as error:
            raise ValueError(
                "Server could not negotiate Xin protocol 1. Check the server address and versions."
            ) from error
        if (
            not isinstance(capabilities, dict)
            or capabilities.get("protocolVersion") != 1
        ):
            raise ValueError(
                "Incompatible server. This client requires Xin protocol 1."
            )
        features = capabilities.get("features")
        if not isinstance(features, list) or not {
            "sessions",
            "execution-replay",
            "trace",
        }.issubset(feature for feature in features if isinstance(feature, str)):
            raise ValueError(
                "Incompatible server. This client needs sessions, execution replay and tracing."
            )
        ws.capabilities = capabilities
        return ws
    except Exception:
        ws.close()
        raise
