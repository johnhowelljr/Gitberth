"""Scenarios 67's, 68's and 73's app. Endpoints:
  /, /about  an HTML page (a page view)
  /boom      500
  (any)      500 for the paths in EDGE_FAIL (comma-separated): a release that broke them (scenario 68)
  /headers   the request's headers, as JSON
  /sse       server-sent events: "one" at once, "two" two seconds later, then the end
  /ws        a WebSocket that echoes the first text message it gets, then closes
Every answer says which release it is (X-Edge-Version: the repo's version.txt, else 1). A repo with broken.txt answers
500 to every path but /headers: a release that broke (scenario 73's rolling release rolls it back).
"""
import base64
import hashlib
import json
import os
import socket
import struct
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PORT = int(os.environ.get("PORT") or "8080")
FAIL = {p for p in (os.environ.get("EDGE_FAIL") or "").split(",") if p}
WS_GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"


def _repo_file(name):
    try:
        with open(os.path.join(os.path.dirname(os.path.abspath(__file__)), name), encoding="utf-8") as f:
            return f.read().strip()
    except OSError:
        return None


VERSION = _repo_file("version.txt") or "1"
BROKEN = _repo_file("broken.txt") is not None


class Handler(BaseHTTPRequestHandler):
    server_version = "gbe2e-edge"

    def _send(self, status, body, content_type):
        data = body.encode()
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(data)))
        self.send_header("X-Edge-Version", VERSION)
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        path = self.path.split("?", 1)[0]
        if path in FAIL or BROKEN and path != "/headers":
            self._send(500, "broken release\n", "text/plain")
        elif path in ("/", "/about"):
            self._send(200, f"<!doctype html><title>edge</title><h1>edge {path}</h1>\n", "text/html; charset=utf-8")
        elif path == "/boom":
            self._send(500, "boom\n", "text/plain")
        elif path == "/headers":
            self._send(200, json.dumps({k.lower(): v for k, v in self.headers.items()}), "application/json")
        elif path == "/sse":
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Cache-Control", "no-cache")
            self.send_header("Connection", "close")
            self.end_headers()
            self.wfile.write(b"data: one\n\n")
            self.wfile.flush()
            time.sleep(2)
            self.wfile.write(b"data: two\n\n")
            self.wfile.flush()
            self.close_connection = True
        elif path == "/ws" and self.headers.get("Upgrade", "").lower() == "websocket":
            accept = base64.b64encode(hashlib.sha1((self.headers["Sec-WebSocket-Key"] + WS_GUID).encode()).digest()).decode()
            self.send_response(101, "Switching Protocols")
            self.send_header("Upgrade", "websocket")
            self.send_header("Connection", "Upgrade")
            self.send_header("Sec-WebSocket-Accept", accept)
            self.end_headers()
            self.wfile.flush()
            head = self.rfile.read(2)
            length = head[1] & 0x7F
            if length == 126:
                length = struct.unpack(">H", self.rfile.read(2))[0]
            mask = self.rfile.read(4)
            payload = bytes(b ^ mask[i % 4] for i, b in enumerate(self.rfile.read(length)))
            self.wfile.write(bytes([0x81, len(payload)]) + payload)
            self.wfile.write(bytes([0x88, 0]))
            self.wfile.flush()
            self.close_connection = True
        else:
            self._send(404, "not found\n", "text/plain")

    def log_message(self, fmt, *args):
        print(f"{self.address_string()} {fmt % args}", flush=True)


if __name__ == "__main__":
    print(f"gbe2e edge app listening on :{PORT} ({socket.gethostname()})", flush=True)
    ThreadingHTTPServer(("0.0.0.0", PORT), Handler).serve_forever()
