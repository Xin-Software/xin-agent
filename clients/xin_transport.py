import json

import websocket


def request(ws, method, params):
    ws.send(
        json.dumps({"jsonrpc": "2.0", "id": method, "method": method, "params": params})
    )
    while True:
        frame = ws.recv()
        if not frame:
            raise websocket.WebSocketConnectionClosedException(
                "Server closed the connection."
            )
        reply = json.loads(frame)
        if reply.get("id") == method:
            if "error" in reply:
                raise ValueError(reply["error"])
            return reply["result"]
