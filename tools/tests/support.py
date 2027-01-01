"""Fixtures shared by the tool tests: temp workspaces (config + catalog + profiles +
contracts), small OpenAPI documents and in-process HTTP stubs on ephemeral ports.

Nothing here depends on a concrete product - every test builds its own files.
"""

from __future__ import annotations

import contextlib
import io
import json
import sys
import tempfile
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

TOOLS_DIR = Path(__file__).resolve().parent.parent
REPO_ROOT = TOOLS_DIR.parent
sys.path.insert(0, str(TOOLS_DIR))

import mock_server  # noqa: E402
import openapi_common as common  # noqa: E402


# ──────────────────────────────────────────────────────────────────────────────
# OpenAPI fixtures
# ──────────────────────────────────────────────────────────────────────────────

def items_spec(resource: str = "items", prefix: str = "/api/v1") -> dict:
    """A secured CRUD API over one resource plus one explicitly anonymous operation."""
    base = f"{prefix}/{resource}"
    item_ref = {"$ref": "#/components/schemas/Item"}
    json_item = {"content": {"application/json": {"schema": item_ref}}}
    id_param = [{"name": "id", "in": "path", "required": True, "schema": {"type": "integer"}}]
    return {
        "openapi": "3.0.1",
        "info": {"title": f"{resource} API", "version": "1"},
        "security": [{"bearer": []}],
        "paths": {
            base: {
                "get": {
                    "operationId": "list",
                    "responses": {"200": {"description": "ok", "content": {"application/json": {
                        "schema": {"type": "array", "items": item_ref}}}}, "401": {"description": "no"}},
                },
                "post": {
                    "operationId": "create",
                    "requestBody": {"required": True, "content": {"application/json": {
                        "schema": {"$ref": "#/components/schemas/CreateItem"}}}},
                    "responses": {"201": {"description": "created", **json_item}},
                },
            },
            f"{base}/public": {
                "get": {
                    "operationId": "listPublic",
                    "security": [],
                    "responses": {"200": {"description": "ok", "content": {"application/json": {
                        "schema": {"type": "array", "items": item_ref}}}}},
                },
            },
            f"{base}/{{id}}": {
                "get": {"operationId": "get", "parameters": id_param,
                        "responses": {"200": {"description": "ok", **json_item},
                                      "404": {"description": "missing"}}},
                "put": {"operationId": "update", "parameters": id_param,
                        "requestBody": {"content": {"application/json": {
                            "schema": {"$ref": "#/components/schemas/CreateItem"}}}},
                        "responses": {"200": {"description": "ok", **json_item}}},
                "delete": {"operationId": "delete", "parameters": id_param,
                           "responses": {"204": {"description": "gone"}}},
            },
        },
        "components": {
            "securitySchemes": {"bearer": {"type": "http", "scheme": "bearer"}},
            "schemas": {
                "Item": {"type": "object", "required": ["id", "name"], "properties": {
                    "id": {"type": "integer"},
                    "name": {"type": "string"},
                    "colour": {"type": "string"},
                    "weight": {"type": "number"},
                }},
                "CreateItem": {"type": "object", "required": ["name"], "properties": {
                    "name": {"type": "string"},
                    "colour": {"type": "string"},
                    "weight": {"type": "number"},
                }},
            },
        },
    }


def token_spec() -> dict:
    """A token issuer: register + login, both return { token: { accessToken } }."""
    session = {"content": {"application/json": {"schema": {"$ref": "#/components/schemas/Session"}}}}

    def operation(schema: str, status: str) -> dict:
        return {"requestBody": {"content": {"application/json": {
                    "schema": {"$ref": f"#/components/schemas/{schema}"}}}},
                "responses": {status: {"description": "ok", **session}}}

    return {
        "openapi": "3.0.1",
        "info": {"title": "token API", "version": "1"},
        "paths": {
            "/auth/register": {"post": operation("Register", "201")},
            "/auth/login": {"post": operation("Login", "200")},
        },
        "components": {"schemas": {
            "Register": {"type": "object", "properties": {
                "username": {"type": "string"}, "email": {"type": "string"},
                "password": {"type": "string"}, "role": {"type": "string"}}},
            "Login": {"type": "object", "properties": {
                "username": {"type": "string"}, "password": {"type": "string"}}},
            "Session": {"type": "object", "properties": {
                "token": {"type": "object", "properties": {"accessToken": {"type": "string"}}}}},
        }},
    }


# ──────────────────────────────────────────────────────────────────────────────
# Temp workspace
# ──────────────────────────────────────────────────────────────────────────────

class Workspace:
    """<tmp>/product/ with openapi-tools.json, services.catalog.json, contracts/ and profiles/."""

    def __init__(self, test) -> None:
        tmp = tempfile.TemporaryDirectory()
        test.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name).resolve()
        self.dir = self.root / "product"
        self.dir.mkdir()
        self.config_path = self.dir / "openapi-tools.json"

    def write(self, relative: str, content: object) -> Path:
        path = self.dir / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content if isinstance(content, str) else json.dumps(content, indent=2),
                        encoding="utf-8")
        return path

    def contract(self, name: str, spec: dict) -> Path:
        return self.write(f"contracts/{name}", spec)

    def catalog(self, services: dict, **extra: object) -> Path:
        return self.write("services.catalog.json",
                          {"ContractsDir": "contracts", "Services": services, **extra})

    def config(self, **extra: object) -> Path:
        data = {"catalog": "services.catalog.json", "collectionName": "Fixture",
                "output": {"collections": "out/collections", "k6": "out/k6", "reports": "out/reports"}}
        data.update(extra)
        return self.write("openapi-tools.json", data)

    def profile(self, name: str, data: dict) -> Path:
        return self.write(f"profiles/{name}.json", data)

    def context(self, environ: dict | None = None, **kwargs) -> common.ToolsContext:
        return common.load_context(str(self.config_path), environ=dict(environ or {}), **kwargs)

    def standard(self, token_url: str = "http://localhost:7001",
                 items_url: str = "http://localhost:7002",
                 notes_url: str = "http://localhost:7003", **config: object) -> "Workspace":
        """Token issuer + two CRUD services, registered in a catalog."""
        self.contract("token.json", token_spec())
        self.contract("items.json", items_spec("items"))
        self.contract("notes.json", items_spec("notes", prefix=""))
        self.catalog({
            "TokenService": {"Key": "token", "BaseUrl": token_url, "Contract": "token.json",
                             "AuthIssuer": True},
            "ItemService": {"Key": "items", "BaseUrl": items_url, "Contract": "items.json"},
            "NoteService": {"Key": "notes", "BaseUrl": notes_url, "Contract": "notes.json"},
        })
        self.config(**config)
        return self


def run_tool(module, *argv: str, environ: dict | None = None) -> tuple[int, str, str]:
    """Run a tool's main() hermetically (no process environment, no .env);
    returns (exit code, stdout, stderr)."""
    out, err = io.StringIO(), io.StringIO()
    with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
        try:
            code = common.run_cli(lambda: module.main(list(argv), environ=dict(environ or {})))
        except SystemExit as exc:      # argparse
            code = exc.code if isinstance(exc.code, int) else 1
    return code, out.getvalue(), err.getvalue()


# ──────────────────────────────────────────────────────────────────────────────
# HTTP stubs (127.0.0.1, ephemeral port)
# ──────────────────────────────────────────────────────────────────────────────

class RecordedRequest:
    def __init__(self, method: str, path: str, headers: dict[str, str], body: str) -> None:
        self.method, self.path, self.headers, self.body = method, path, headers, body

    def header(self, name: str) -> str | None:
        return self.headers.get(name.lower())

    def __repr__(self) -> str:
        return f"{self.method} {self.path}"


class _Server:
    def __init__(self, test, handler_class) -> None:
        self.httpd = ThreadingHTTPServer(("127.0.0.1", 0), handler_class)
        self.url = f"http://127.0.0.1:{self.httpd.server_address[1]}"
        # a short poll interval keeps shutdown() - and with it every test - fast
        thread = threading.Thread(target=self.httpd.serve_forever, args=(0.02,), daemon=True)
        thread.start()
        test.addCleanup(self._stop)

    def _stop(self) -> None:
        self.httpd.shutdown()
        self.httpd.server_close()


class StubServer(_Server):
    """Answers every request with respond(request) -> (status, json body | str | None)
    and records what it received."""

    def __init__(self, test, respond) -> None:
        self.requests: list[RecordedRequest] = []
        stub = self

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, fmt, *args):
                pass

            def _handle(self):
                length = int(self.headers.get("Content-Length") or 0)
                body = self.rfile.read(length).decode("utf-8") if length else ""
                request = RecordedRequest(self.command, self.path,
                                          {k.lower(): v for k, v in self.headers.items()}, body)
                stub.requests.append(request)
                status, payload = respond(request)
                data = b"" if payload is None else (
                    payload if isinstance(payload, str) else json.dumps(payload)).encode("utf-8")
                self.send_response(status)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)

            do_GET = do_POST = do_PUT = do_PATCH = do_DELETE = _handle

        super().__init__(test, Handler)


class MockService(_Server):
    """The spec-driven mock of tools/mock_server.py for one contract, recording requests."""

    def __init__(self, test, spec: dict, is_auth_issuer: bool = False,
                 auth: common.AuthSettings | None = None) -> None:
        self.requests: list[RecordedRequest] = []
        service = common.Service(name="Fixture", key="fixture", default_base_url="", base_url="",
                                 base_url_source="test", contract_path=None,
                                 is_auth_issuer=is_auth_issuer)
        base = mock_server.make_handler(service, spec, common.extract_endpoints(spec),
                                        mock_server.MockState(), auth=auth)
        log = self.requests

        class Recording(base):
            def _recorded(self):
                log.append(RecordedRequest(self.command, self.path,
                                           {k.lower(): v for k, v in self.headers.items()}, ""))
                base._handle(self)

            do_GET = do_POST = do_PUT = do_PATCH = do_DELETE = _recorded

        super().__init__(test, Recording)
