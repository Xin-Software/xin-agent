"""Endpoint validation, negotiated connections and protected local profiles."""

from contextlib import contextmanager
import errno
import fcntl
import ipaddress
import json
import os
from pathlib import Path
import socket
import ssl
import stat
import tempfile
import tomllib
import uuid
from urllib.parse import urlsplit

import websocket

from xin_transport import request


def directory(app):
    return Path(os.environ.get("XDG_CONFIG_HOME") or Path.home() / ".config") / app


def private_dir(path, create=False):
    if create:
        path.mkdir(mode=0o700, parents=True, exist_ok=True)
    info = path.lstat()
    if (
        path.resolve() != path
        or info.st_uid != os.getuid()
        or info.st_mode != stat.S_IFDIR | 0o700
    ):
        raise ValueError(
            f"Expected a private directory owned by this user (0700): {path}"
        )


def private_open(path, flags=os.O_RDONLY):
    fd = os.open(path, flags | os.O_NOFOLLOW | os.O_NONBLOCK, 0o600)
    info = os.fstat(fd)
    if (
        info.st_mode != stat.S_IFREG | 0o600
        or info.st_uid != os.getuid()
        or info.st_nlink != 1
    ):
        os.close(fd)
        raise ValueError(
            f"Expected a private, single-link file owned by this user (0600): {path}"
        )
    return os.fdopen(fd, "rb")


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
    _ = parts.port  # Validate port even when the caller is only saving a profile.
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


def installed_url():
    if os.getenv("XIN_LOCAL_URL"):
        return endpoint(os.environ["XIN_LOCAL_URL"])
    server = {}
    try:
        root = directory("xin-agent")
        private_dir(root)
        with private_open(root / "config.toml") as handle:
            server = tomllib.load(handle).get("server", {})
    except FileNotFoundError:
        pass
    if not isinstance(server, dict):
        raise ValueError(
            "Invalid local server configuration. Run xin-agent config validate."
        )
    port = os.getenv("XIN_PORT") or server.get("port", 7331)
    return endpoint(f"http://127.0.0.1:{port}")


def local_credential(url, operator=False):
    if url != installed_url() or urlsplit(url).hostname != "127.0.0.1":
        return ""
    root = directory("xin-agent")
    try:
        private_dir(root)
        with private_open(
            root / ("auth.json" if operator else "runner.token")
        ) as handle:
            return (
                json.load(handle)["credentials"]["server.operator"]
                if operator
                else handle.read(257).decode().strip()
            )
    except FileNotFoundError:
        return ""
    except (KeyError, TypeError, UnicodeError) as exc:
        raise ValueError(
            "Invalid local server credentials. Run xin-agent doctor."
        ) from exc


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
    options = {}
    if url.startswith("wss://"):
        context = ssl.create_default_context()
        if not context.get_ca_certs():
            import certifi

            context.load_verify_locations(certifi.where())
        options["sslopt"] = {"context": context}
    ws = websocket.create_connection(
        url,
        timeout=5,
        suppress_origin=True,
        redirect_limit=0,
        header=["Authorization: Bearer " + token],
        **options,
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


def connection_error(exc):
    if isinstance(exc, websocket.WebSocketBadStatusException):
        return (
            f"Authentication rejected (HTTP {exc.status_code}). Check the credential for this server."
            if exc.status_code in (401, 403)
            else f"Server refused the connection (HTTP {exc.status_code}). Check the address."
        )
    if isinstance(exc, ssl.SSLError):
        return "TLS verification failed. Check the hostname, certificate chain and trusted certificate authorities."
    if isinstance(exc, (socket.gaierror, websocket.WebSocketAddressException)):
        return "Server name could not be resolved. Check the hostname and DNS."
    if (
        isinstance(exc, OSError)
        and exc.errno in (errno.ELOOP, errno.EACCES, errno.EPERM)
        and exc.filename
    ):
        return "Local client or server credentials could not be opened safely. Check file ownership, permissions and symbolic links."
    if isinstance(exc, ValueError):
        return str(exc)
    return "Server unavailable. Check the address and network. For a local installation, run xin-agent status."


class Profiles:
    def __init__(self):
        self.root = directory("xin")

    def read(self, name):
        try:
            private_dir(self.root)
            with private_open(self.root / name) as handle:
                if name.endswith(".toml"):
                    return tomllib.load(handle)
                auth = json.load(handle)
                if not isinstance(auth, dict) or not all(
                    isinstance(v, str) for v in auth.values()
                ):
                    raise ValueError(
                        "Invalid client credential file. Restore auth.json from a private backup."
                    )
                return auth
        except FileNotFoundError:
            return {}

    def config(self):
        data = self.read("config.toml")
        if data.get("schema_version", 1) != 1:
            raise ValueError(
                "Unsupported client configuration version. Update the client."
            )
        if not isinstance(data, dict) or not isinstance(
            data.get("connections", {}), dict
        ):
            raise ValueError(
                "Invalid client configuration. Check the connections tables in config.toml."
            )
        for profile in data.get("connections", {}).values():
            if not isinstance(profile, dict) or not all(
                isinstance(profile.get(k), str)
                for k in ("name", "endpoint", "credential")
            ):
                raise ValueError(
                    "Invalid saved server. Each connection needs a name, endpoint and credential reference."
                )
            if not profile["name"].isprintable():
                raise ValueError("Invalid display name in client configuration.")
            endpoint(profile["endpoint"])
        default = data.get("default_connection", "")
        if not isinstance(default, str) or (
            default and default not in data.get("connections", {})
        ):
            raise ValueError("The default connection is missing from config.toml.")
        data.setdefault("connections", {})
        return data

    @contextmanager
    def locked(self):
        private_dir(self.root, True)
        with private_open(self.root / ".lock", os.O_RDWR | os.O_CREAT) as handle:
            fcntl.flock(handle, fcntl.LOCK_EX)
            yield

    def write(self, name, data):
        if name == "config.toml":
            quote = lambda s: json.dumps(s, ensure_ascii=False)
            lines = [
                "schema_version = 1",
                "default_connection = " + quote(data.get("default_connection", "")),
            ]
            for key, profile in data["connections"].items():
                lines.extend(["", "[connections." + quote(key) + "]"])
                lines.extend(quote(k) + " = " + quote(v) for k, v in profile.items())
            contents = "\n".join(lines) + "\n"
        else:
            contents = json.dumps(data)
        fd, temporary = tempfile.mkstemp(dir=self.root)
        try:
            with os.fdopen(fd, "w") as handle:
                handle.write(contents)
                handle.flush()
                os.fsync(handle.fileno())
            os.replace(temporary, self.root / name)
            fd = os.open(self.root, os.O_DIRECTORY)
            try:
                os.fsync(fd)
            finally:
                os.close(fd)
        finally:
            Path(temporary).unlink(missing_ok=True)

    def save(self, name, address, token="", key=None, local=False):
        address = endpoint(address)
        name = name.strip()
        if not name or len(name) > 80 or not name.isprintable():
            raise ValueError("Choose a printable server name of 1 to 80 characters.")
        if local and address != installed_url():
            raise ValueError(
                "Local authentication requires the installed server address."
            )
        with self.locked():
            config = self.config()
            profiles = config["connections"]
            if any(
                p["name"].casefold() == name.casefold()
                for k, p in profiles.items()
                if k != key
            ):
                raise ValueError("This server name is already in use.")
            old = profiles[key] if key else {}
            key = key or uuid.uuid4().hex
            auth = self.read("auth.json")
            ref = old.get("credential", "") if old.get("endpoint") == address else ""
            if local:
                ref = "local"
            elif token:
                ref = uuid.uuid4().hex
                auth[ref] = token
                self.write("auth.json", auth)
            elif ref == "local":
                ref = ""
            profiles[key] = dict(name=name, endpoint=address, credential=ref)
            if (
                old.get("endpoint") == address
                and old.get("session")
                and old.get("credential") == ref
            ):
                profiles[key]["session"] = old["session"]
            config["default_connection"] = config.get("default_connection") or key
            self.write("config.toml", config)
            self.prune(auth, profiles)
            return key

    def prune(self, auth, profiles):
        used = {p["credential"] for p in profiles.values()}
        filtered = {k: v for k, v in auth.items() if k in used}
        if filtered != auth:
            self.write("auth.json", filtered)

    def remove(self, key):
        with self.locked():
            config = self.config()
            del config["connections"][key]
            if config.get("default_connection") == key:
                config["default_connection"] = ""
            self.write("config.toml", config)
            self.prune(self.read("auth.json"), config["connections"])

    def remember(self, key, profile, session=None):
        with self.locked():
            config = self.config()
            current = config["connections"].get(key)
            if not current or any(
                current.get(k) != profile.get(k) for k in ("endpoint", "credential")
            ):
                return
            if session is None:
                config["default_connection"] = key
            else:
                current["session"] = session
            self.write("config.toml", config)

    def token(self, profile):
        ref = profile["credential"]
        if ref == "local":
            return local_credential(profile["endpoint"])
        return self.read("auth.json").get(ref, "")
