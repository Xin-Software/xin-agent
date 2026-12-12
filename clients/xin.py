#!/usr/bin/env python3
"""JSON-RPC command-line client. Install websocket-client==1.9.0."""
import argparse
import json
import os
import time

import websocket


from xin_transport import request


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("method", help="RPC method, or follow to observe execution records")
    parser.add_argument("params", nargs="?", default="{}", help="JSON object")
    parser.add_argument("--operator", action="store_true")
    parser.add_argument("--url", default=f"ws://127.0.0.1:{os.environ.get('XIN_PORT', '7331')}/v1/ws")
    args = parser.parse_args()
    params = json.loads(args.params)
    token = os.environ["XIN_OPERATOR_TOKEN" if args.operator else "XIN_RUNNER_TOKEN"]
    while True:
        try:
            ws = websocket.create_connection(args.url, suppress_origin=True, timeout=15,
                                             header=["Authorization: Bearer " + token])
            try:
                request(ws, "initialize", {})
                if args.method != "follow":
                    print(json.dumps(request(ws, args.method, params), indent=2))
                    return
                execution_id = params["executionId"]
                request(ws, "execution/subscribe", {"executionId": execution_id})
                terminal = ("completed", "cancelled", "uncertain", "failed", "interrupted")
                # Query after subscription: changes racing with the query are harmless
                # invalidations. Reconnection always reconciles authoritative state.
                while True:
                    state = request(ws, "execution/detail", {"executionId": execution_id})
                    print(json.dumps(state), flush=True)
                    print(json.dumps(request(ws, "interaction/list", {"runId": execution_id})), flush=True)
                    if state["status"] in terminal:
                        return
                    while True:
                        frame = ws.recv()
                        if not frame:
                            raise websocket.WebSocketConnectionClosedException("Server closed the connection")
                        reply = json.loads(frame)
                        if (reply.get("method") == "execution/changed"
                                and reply["params"]["executionId"] == execution_id):
                            break
            finally:
                ws.close()
        except websocket.WebSocketBadStatusException as error:
            if error.status_code in (401, 403):
                parser.exit(1, f"Access denied by {args.url} (HTTP {error.status_code}). Check the token and port for the running instance.\n")
            if args.method != "follow" or error.status_code not in (502, 503, 504):
                raise
            time.sleep(1)
        except (OSError, websocket.WebSocketException):
            if args.method != "follow": raise
            time.sleep(1)


if __name__ == "__main__":
    main()
