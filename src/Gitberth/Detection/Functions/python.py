# Gitberth's Python worker: runs a site's Python functions (api/*.py) the way Vercel's Python runtime does, in the site's
# container. Written into the image by Gitberth (from src/Gitberth/Detection/Functions in Gitberth's repo); the
# functions server starts it, keeps it running and sends it each Python function's requests, naming the function's file
# in X-Gitberth-Function. A function is a module with a class handler(BaseHTTPRequestHandler), or an app variable: a
# WSGI app (Flask) or an ASGI app (FastAPI, Starlette).
import asyncio
import importlib.util
import inspect
import io
import os
import queue
import re
import sys
import threading
import traceback
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import unquote, urlsplit

ROOT = sys.argv[1] if len(sys.argv) > 1 else "/srv/app"
PORT = int(sys.argv[2]) if len(sys.argv) > 2 else 3002
FAILED = b"A server error has occurred\n\nFUNCTION_INVOCATION_FAILED\n"
LOAD_FAILED = b"This function couldn't load (FUNCTION_INVOCATION_FAILED). The app's log says why.\n"

modules = {}
lock = threading.Lock()
loop = None


def say(text):
    print("gitberth: " + text, file=sys.stderr, flush=True)


def load(relative):
    """The function's module, loaded once: its folder and the app's on sys.path, as Vercel runs it."""
    with lock:
        if relative in modules:
            return modules[relative]
        path = os.path.join(ROOT, relative)
        for folder in (os.path.dirname(path), ROOT):
            if folder not in sys.path:
                sys.path.insert(0, folder)
        spec = importlib.util.spec_from_file_location("gitberth_fn_" + re.sub(r"\W", "_", relative), path)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        app = getattr(module, "app", None)
        if app is not None and is_asgi(app):
            lifespan(app)
        modules[relative] = module
        return module


def is_asgi(app):
    call = app if inspect.isfunction(app) or inspect.ismethod(app) else getattr(app, "__call__", None)
    return inspect.iscoroutinefunction(call) or inspect.iscoroutinefunction(app)


def event_loop():
    """One event loop for every ASGI app, in a thread of its own, so an app's state (a pool, a client) lasts."""
    global loop
    if loop is None:
        created = asyncio.new_event_loop()
        threading.Thread(target=created.run_forever, daemon=True).start()
        loop = created
    return loop


def lifespan(app):
    """An ASGI app's startup (FastAPI's lifespan), once, when it loads; an app without one is fine."""

    async def run():
        inbox = asyncio.Queue()
        inbox.put_nowait({"type": "lifespan.startup"})
        started = asyncio.get_running_loop().create_future()

        async def receive():
            return await inbox.get()

        async def send(message):
            if message["type"].startswith("lifespan.startup") and not started.done():
                started.set_result(message)

        task = asyncio.ensure_future(app({"type": "lifespan", "asgi": {"version": "3.0", "spec_version": "2.0"}, "state": {}}, receive, send))
        await asyncio.wait([task, started], timeout=60, return_when=asyncio.FIRST_COMPLETED)
        if started.done() and started.result()["type"] == "lifespan.startup.failed":
            say("the app's startup failed: " + str(started.result().get("message", "")))

    try:
        asyncio.run_coroutine_threadsafe(run(), event_loop()).result(70)
    except Exception:
        pass


class Dispatch(BaseHTTPRequestHandler):
    """Reads a request's head, then hands it to the function: its own handler class, or its app."""

    protocol_version = "HTTP/1.0"
    app = None

    def log_message(self, format, *args):
        pass

    def parse_request(self):
        if not super().parse_request():
            return False
        relative = self.headers.get("x-gitberth-function", "")
        del self.headers["x-gitberth-function"]
        try:
            module = load(relative)
        except BaseException:
            say(relative + " couldn't load:")
            traceback.print_exc()
            self.plain(500, LOAD_FAILED)
            return False
        handler = getattr(module, "handler", None)
        if inspect.isclass(handler) and issubclass(handler, BaseHTTPRequestHandler):
            # The function's own class takes the request from here, as Vercel's runtime runs it.
            self.__class__ = handler
            return True
        app = getattr(module, "app", None)
        if app is None:
            say(relative + " has no handler class and no app: define class handler(BaseHTTPRequestHandler), or app (WSGI or ASGI)")
            self.plain(500, FAILED)
            return False
        self.app = app
        self.function = relative
        return True

    def __getattr__(self, name):
        if name.startswith("do_") and self.app is not None:
            return self.run_app
        raise AttributeError(name)

    def plain(self, status, body):
        self.send_response(status)
        self.send_header("Content-Type", "text/plain; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)
        self.close_connection = True

    def facts(self):
        url = urlsplit(self.path)
        proto = (self.headers.get("x-forwarded-proto") or "http").split(",")[0].strip()
        host = (self.headers.get("x-forwarded-host") or self.headers.get("host") or "localhost").split(",")[0].strip()
        name, _, port = host.partition(":")
        port = int(port) if port.isdigit() else (443 if proto == "https" else 80)
        client = self.headers.get("x-real-ip") or self.client_address[0]
        return url, proto, name, port, client

    def run_app(self):
        length = int(self.headers.get("content-length") or 0)
        body = self.rfile.read(length) if length > 0 else b""
        try:
            if is_asgi(self.app):
                self.run_asgi(body)
            else:
                self.run_wsgi(body)
        except BaseException:
            say(self.function + " failed:")
            traceback.print_exc()
            if not getattr(self, "started", False):
                self.plain(500, FAILED)

    def run_wsgi(self, body):
        url, proto, host, port, client = self.facts()
        environ = {
            "REQUEST_METHOD": self.command,
            "SCRIPT_NAME": "",
            "PATH_INFO": unquote(url.path, encoding="latin-1"),
            "QUERY_STRING": url.query,
            "CONTENT_TYPE": self.headers.get("content-type", ""),
            "CONTENT_LENGTH": str(len(body)),
            "SERVER_NAME": host,
            "SERVER_PORT": str(port),
            "SERVER_PROTOCOL": "HTTP/1.1",
            "REMOTE_ADDR": client,
            "wsgi.version": (1, 0),
            "wsgi.url_scheme": proto,
            "wsgi.input": io.BytesIO(body),
            "wsgi.errors": sys.stderr,
            "wsgi.multithread": True,
            "wsgi.multiprocess": False,
            "wsgi.run_once": False,
        }
        for key, value in self.headers.items():
            name = key.upper().replace("-", "_")
            if name in ("CONTENT_TYPE", "CONTENT_LENGTH"):
                continue
            name = "HTTP_" + name
            environ[name] = environ[name] + "," + value if name in environ else value
        state = {}

        def start_response(status, headers, exc_info=None):
            if exc_info and getattr(self, "started", False):
                raise exc_info[1].with_traceback(exc_info[2])
            state["status"], state["headers"] = status, headers
            return write

        def write(data):
            if not getattr(self, "started", False):
                code, _, reason = state["status"].partition(" ")
                self.send_response(int(code), reason or None)
                for key, value in state["headers"]:
                    self.send_header(key, value)
                self.end_headers()
                self.started = True
            if data and self.command != "HEAD":
                self.wfile.write(data)
                self.wfile.flush()

        result = self.app(environ, start_response)
        try:
            for chunk in result:
                write(chunk)
            if not getattr(self, "started", False):
                write(b"")
        finally:
            close = getattr(result, "close", None)
            if close:
                close()

    def run_asgi(self, body):
        url, proto, host, port, client = self.facts()
        scope = {
            "type": "http",
            "asgi": {"version": "3.0", "spec_version": "2.3"},
            "http_version": "1.1",
            "method": self.command,
            "scheme": proto,
            "path": unquote(url.path),
            "raw_path": url.path.encode("latin-1", "replace"),
            "query_string": url.query.encode("latin-1", "replace"),
            "root_path": "",
            "headers": [(k.lower().encode("latin-1"), v.encode("latin-1", "replace")) for k, v in self.headers.items()],
            "client": (client, 0),
            "server": (host, port),
            "state": {},
        }
        messages = queue.Queue()
        loop = event_loop()
        done = asyncio.Event()
        sent = {"body": False}

        async def receive():
            if not sent["body"]:
                sent["body"] = True
                return {"type": "http.request", "body": body, "more_body": False}
            await done.wait()
            return {"type": "http.disconnect"}

        async def send(message):
            messages.put(message)

        future = asyncio.run_coroutine_threadsafe(self.app(scope, receive, send), loop)
        future.add_done_callback(lambda f: messages.put(None))
        try:
            while True:
                message = messages.get()
                if message is None:
                    break
                if message["type"] == "http.response.start":
                    self.send_response(message["status"])
                    for key, value in message.get("headers", []):
                        self.send_header(key.decode("latin-1"), value.decode("latin-1"))
                    self.end_headers()
                    self.started = True
                elif message["type"] == "http.response.body":
                    data = message.get("body", b"")
                    if data and self.command != "HEAD":
                        self.wfile.write(data)
                        self.wfile.flush()
        finally:
            loop.call_soon_threadsafe(done.set)
        error = future.exception()
        if error is not None:
            raise error


class Server(ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = True


if __name__ == "__main__":
    os.chdir(ROOT)
    server = Server(("127.0.0.1", PORT), Dispatch)
    say("the Python worker is ready")
    server.serve_forever()
