#!/usr/bin/env python3
"""JSON-RPC command-line client. Install websocket-client==1.9.0."""
import argparse
import json
import os
import time

import websocket


class ReplayGap(Exception):
    pass


def request(ws, method, params):
    ws.send(json.dumps({"jsonrpc": "2.0", "id": method, "method": method, "params": params}))
    while True:
        reply = json.loads(ws.recv())
        if reply.get("id") == method:
            if "error" in reply:
                if reply["error"].get("code") == -32009:
                    raise ReplayGap(reply["error"].get("data"))
                raise ValueError(reply["error"])
            return reply["result"]


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("method", help="RPC method, or follow to replay and stream a run")
    parser.add_argument("params", nargs="?", default="{}", help="JSON object")
    parser.add_argument("--operator", action="store_true")
    parser.add_argument("--url", default=f"ws://127.0.0.1:{os.environ.get('XIN_PORT', '7331')}/v1/ws")
    args = parser.parse_args()
    params = json.loads(args.params)
    token = os.environ["XIN_OPERATOR_TOKEN" if args.operator else "XIN_RUNNER_TOKEN"]
    cursor = params.get("afterSequence", 0)
    while True:
        try:
            ws = websocket.create_connection(args.url, suppress_origin=True, timeout=15,
                                             header=["Authorization: Bearer " + token])
            try:
                request(ws, "initialize", {})
                if args.method != "follow":
                    print(json.dumps(request(ws, args.method, params), indent=2))
                    return
                run_id = params["runId"]
                print(json.dumps(request(ws, "interaction/list", {"runId": run_id})), flush=True)
                state = request(ws, "run/get", {"runId": run_id})
                request(ws, "execution/subscribe", {"runId": run_id, "afterSequence": cursor})
                terminal = ("completed", "cancelled", "uncertain", "failed", "interrupted")
                if state["state"] in terminal:
                    while True:
                        page = request(ws, "execution/replay", {"runId": run_id, "afterSequence": cursor})
                        if not page: break
                        for item in page:
                            print(json.dumps(item), flush=True)
                            cursor = item["sequence"]
                    print(json.dumps(state), flush=True)
                    return
                while True:
                    reply = json.loads(ws.recv())
                    if reply.get("method") == "execution/gap":
                        raise ReplayGap(reply["params"])
                    item = reply["params"]
                    if item["sequence"] <= cursor: continue
                    if item["sequence"] != cursor + 1: raise ValueError("unexpected sequence")
                    print(json.dumps(item), flush=True)
                    cursor = item["sequence"]
                    if item["type"] in {"execution." + s for s in terminal}:
                        print(json.dumps(request(ws, "run/get", {"runId": run_id})), flush=True)
                        return
            except ReplayGap as gap:
                if args.method != "follow":
                    raise
                print(json.dumps({"replayGap": gap.args[0]}), flush=True)
                print(json.dumps(request(ws, "run/get", {"runId": run_id})), flush=True)
                print(json.dumps(request(ws, "interaction/list", {"runId": run_id})), flush=True)
                while True:
                    page = request(ws, "execution/trace", {"runId": run_id, "afterSequence": cursor})
                    if not page: break
                    for item in page:
                        if item["sequence"] != cursor + 1:
                            raise ValueError("trace has an unrecoverable gap")
                        print(json.dumps(item), flush=True)
                        cursor = item["sequence"]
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
