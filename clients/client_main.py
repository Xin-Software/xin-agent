"""Xin terminal client entry point."""

import argparse
from importlib.metadata import version
import os
from pathlib import Path
import sys

from connections import Profiles, connection_error, open_service
import websocket


def main():
    parser = argparse.ArgumentParser(
        prog="xin", description="Connect to a Xin Agent execution server."
    )
    parser.add_argument(
        "--operator",
        action="store_true",
        help="allow explicit use of the protected local operator credential",
    )
    commands = parser.add_subparsers(dest="command")
    for name, help_text in (
        ("chat", "Conversations and sessions"),
        ("workflows", "Workflow authoring"),
        ("activity", "Execution activity"),
        ("pending", "Inspect pending human requests"),
        ("servers", "Manage saved servers"),
        ("version", "Show client version"),
        ("doctor", "Check client settings and selected connection"),
    ):
        commands.add_parser(name, help=help_text)
    commands.add_parser("connect", help="Open a saved connection").add_argument("name")
    update = commands.add_parser("update", help="Install the latest client release")
    update.add_argument("--check", action="store_true")
    update.add_argument("--version")
    commands.add_parser("uninstall", help="Remove the installed client").add_argument(
        "--purge", action="store_true"
    )
    args = parser.parse_args()
    if args.command == "version":
        print(version("xin-agent-client"))
        return
    if args.command in ("update", "uninstall"):
        script = Path(sys.executable).resolve().parent / "install-client.sh"
        if not getattr(sys, "frozen", False) or not script.is_file():
            parser.exit(
                1,
                "Manage this Python installation with its package manager. Standalone installations support xin update and uninstall.\n",
            )
        active = Path.home() / ".local/lib/xin/current/xin"
        if Path(sys.executable).resolve() != active.resolve():
            parser.exit(
                1,
                "This copy is outside the active installation. Run the client installer first.\n",
            )
        opts = sys.argv[sys.argv.index(args.command) + 1 :]
        original = os.environ.pop("LD_LIBRARY_PATH_ORIG", None)
        if original is None:
            os.environ.pop("LD_LIBRARY_PATH", None)
        else:
            os.environ["LD_LIBRARY_PATH"] = original
        os.environ["PYINSTALLER_RESET_ENVIRONMENT"] = "1"
        os.execvp(
            "bash",
            [
                "bash",
                str(script),
                *(["--uninstall"] if args.command == "uninstall" else []),
                *opts,
            ],
        )
    store = Profiles()
    try:
        config = store.config()
        key = config.get("default_connection") or None
        profiles = config["connections"]
        view = args.command or "chat"
        if view == "connect":
            key = next(
                (
                    k
                    for k, p in profiles.items()
                    if k == args.name or p["name"].casefold() == args.name.casefold()
                ),
                None,
            )
            if not key:
                parser.exit(
                    1,
                    "Unknown connection. Run xin servers to add or select a server.\n",
                )
        if view == "doctor":
            if getattr(sys, "frozen", False):
                root = Path(sys.executable).resolve().parent
                if (
                    not (root / "install-client.sh").is_file()
                    or not (root / "_internal").is_dir()
                ):
                    parser.exit(
                        1,
                        "Incomplete client installation. Reinstall using install-client.sh.\n",
                    )
            store.read("auth.json")
            print(
                "Client",
                version("xin-agent-client"),
                "· configuration and credential permissions checked",
            )
            if key:
                profile = profiles[key]
                ws = open_service(profile["endpoint"], store.token(profile))
                try:
                    print(
                        f"{profile['name']} · {profile['endpoint']} · protocol 1 · verified runner connection"
                    )
                    features = [
                        item
                        for item in ws.capabilities["features"]
                        if isinstance(item, str) and item.isprintable()
                    ]
                    print("Capabilities:", ", ".join(features))
                finally:
                    ws.close()
            else:
                print("No default connection. Run xin servers to add one.")
            return
        from xin_tui import XinApp

        while True:
            result = XinApp(
                store=store, profile=key, view=view, operator=args.operator
            ).run()
            if not result:
                return
            view, key = result
    except (OSError, ValueError, KeyError, websocket.WebSocketException) as exc:
        parser.exit(1, connection_error(exc) + "\n")


if __name__ == "__main__":
    main()
