#!/usr/bin/env python3
"""
Generic OpenAPI mock server. Pure Python stdlib — no deps.

Serves every service that is part of the run (service catalog, narrowed by the
customer profile) on the host:port of its effective base URL, with behaviour
derived entirely from the committed contract:

  - endpoints marked with a security requirement reject requests without the
    configured credential header (401) - `Authorization: Bearer ...` by default
  - POST stores an in-memory resource (id auto-increment) and returns a
    schema-conformant body merged with the request payload
  - GET /resource returns the stored list; GET /resource/{id} returns the
    item or 404; PUT updates or 404s; DELETE removes (204) or 404s
  - the token issuer's register/login endpoints return a fake token in the
    shape its response schema declares

Use it to develop and debug the test framework, collections, k6 scripts and
the smoke runner without starting the real services:

    python3 tools/mock_server.py                    # every enabled service, Ctrl+C to stop
    python3 tools/mock_server.py --service billing --service stock
    python3 tools/mock_server.py --profile acme     # only the services of a customer profile

Ports follow the base URLs, so TEST_Services__<Name>__BaseUrl=http://localhost:<port>
moves a mock (set the same variable for the tool that calls it). Every service
needs its own local host:port. Exit code 2 = usage or configuration error.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
import threading
from dataclasses import dataclass
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import urlsplit

sys.path.insert(0, str(Path(__file__).resolve().parent))
from openapi_common import (  # noqa: E402
    EXIT_OK, AuthSettings, Endpoint, Env, ExampleHints, Service, ToolError, ToolsContext,
    add_common_arguments, configure_console, example_value, extract_endpoints, is_loopback_host,
    load_context, load_spec, resolve_auth_settings, resource_of, run_cli,
)

BIND_ADDRESS = "127.0.0.1"


@dataclass
class Binding:
    """Where the mock of one service listens."""
    service: Service
    port: int
    prefix: str      # path part of the base URL, e.g. "/billing" for http://localhost:8080/billing


def _override_hint(service: Service) -> str:
    return f"{Env.setting_name('Services', service.name, 'BaseUrl')}=http://localhost:<free port>"


def plan_bindings(services: list[Service]) -> list[Binding]:
    """Derive one local port per service from its effective base URL. Raises
    ToolError when a base URL is not local or two services share a host:port."""
    bindings: list[Binding] = []
    taken: dict[int, Service] = {}
    for service in services:
        url = urlsplit(service.base_url)
        if url.scheme not in ("http", "https") or not url.hostname:
            raise ToolError(f"service {service.name} has no usable base URL ('{service.base_url}') - "
                            f"set {_override_hint(service)}")
        if not is_loopback_host(url.hostname):
            raise ToolError(
                f"service {service.name} resolves to {service.base_url} ({service.base_url_source}), "
                f"which is not a local address - the mock listens on localhost only. "
                f"Set {_override_hint(service)} for the mock and for the tool that calls it.")
        try:
            port = url.port or (443 if url.scheme == "https" else 80)
        except ValueError:
            raise ToolError(f"service {service.name} has an invalid port in its base URL "
                            f"'{service.base_url}'") from None
        if port in taken:
            other = taken[port]
            raise ToolError(
                f"services {other.name} and {service.name} both resolve to localhost:{port} "
                f"({other.base_url} / {service.base_url}) - the mock needs one port per service. "
                f"Move one of them, e.g. {_override_hint(service)}")
        taken[port] = service
        bindings.append(Binding(service, port, url.path.rstrip("/")))
    return bindings


def path_regex(path: str, prefix: str = "") -> re.Pattern:
    pattern = re.sub(r"\\\{[^/}]+\\\}", r"([^/]+)", re.escape(prefix + path))
    return re.compile(f"^{pattern}/?$")


def merge_request_fields(response: object, request: dict) -> object:
    """Overlay request payload values onto a schema-example response so the
    mock echoes back what was sent (case-insensitive name matching, applied
    recursively so nested response objects pick up flat request fields)."""
    if not isinstance(response, dict):
        return response
    lowered = {k.lower(): v for k, v in request.items()}
    merged = {}
    for key, value in response.items():
        if isinstance(value, dict):
            merged[key] = merge_request_fields(value, request)
        elif key.lower() in lowered and type(lowered[key.lower()]) is type(value):
            merged[key] = lowered[key.lower()]
        else:
            merged[key] = value
    return merged


class MockState:
    """Per-service in-memory resource store."""

    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.stores: dict[str, dict[int, dict]] = {}
        self.next_id = 1

    def create(self, resource: str, item: dict) -> dict:
        with self.lock:
            item = dict(item)
            item["id"] = self.next_id
            self.next_id += 1
            self.stores.setdefault(resource, {})[item["id"]] = item
            return item


def make_handler(service: Service, spec: dict, endpoints: list[Endpoint],
                 state: MockState, hints: ExampleHints | None = None,
                 auth: AuthSettings | None = None, prefix: str = ""):
    routes = [(ep, path_regex(ep.path, prefix)) for ep in endpoints]
    auth = auth or AuthSettings()
    # a value prefix is expected only for scheme-based modes ("Bearer <token>")
    required_prefix = "" if auth.mode == "ApiKey" or not auth.scheme else auth.scheme + " "

    class Handler(BaseHTTPRequestHandler):
        server_version = "OpenApiMock/1.0"

        def log_message(self, fmt, *args):  # quiet by default
            pass

        def _send(self, status: int, body: object | None = None) -> None:
            payload = json.dumps(body).encode() if body is not None else b""
            self.send_response(status)
            if payload:
                self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            if self.command != "HEAD":
                self.wfile.write(payload)

        def _read_body(self) -> dict:
            length = int(self.headers.get("Content-Length") or 0)
            if not length:
                return {}
            try:
                parsed = json.loads(self.rfile.read(length))
                return parsed if isinstance(parsed, dict) else {}
            except json.JSONDecodeError:
                return {}

        def _authorized(self) -> bool:
            credential = self.headers.get(auth.header_name) or ""
            return credential.startswith(required_prefix) and len(credential) > len(required_prefix)

        def _handle(self) -> None:
            path = urlsplit(self.path).path
            method = self.command.upper()

            match_ep: Endpoint | None = None
            match_groups: tuple = ()
            for ep, rx in routes:
                m = rx.match(path)
                if m and ep.method == method:
                    match_ep, match_groups = ep, m.groups()
                    break
            if match_ep is None:
                self._send(404, {"error": f"no mock route for {method} {path}"})
                return

            if match_ep.requires_auth and not self._authorized():
                self._send(401)
                return

            resource = resource_of(match_ep.path)
            success = match_ep.success_status or 200
            response_schema = match_ep.responses.get(success)
            body = self._read_body()

            # token issuer endpoints: return the declared response shape
            if service.is_auth_issuer:
                example = example_value(spec, response_schema, hints=hints) if response_schema else {}
                self._send(success, merge_request_fields(example, body))
                return

            has_id_param = "{id" in match_ep.path.lower()
            item_id = None
            if has_id_param and match_groups:
                try:
                    item_id = int(match_groups[0])
                except ValueError:
                    self._send(400, {"error": "invalid id"})
                    return

            store = state.stores.setdefault(resource, {})

            if method == "POST":
                example = example_value(spec, response_schema, hints=hints) if response_schema else {}
                item = merge_request_fields(example, body)
                item = state.create(resource, item if isinstance(item, dict) else {})
                self._send(success, item)
            elif method in ("PUT", "PATCH"):
                if item_id not in store:
                    self._send(404)
                    return
                store[item_id] = merge_request_fields(store[item_id], body)
                self._send(success, store[item_id])
            elif method == "DELETE":
                if item_id not in store:
                    self._send(404)
                    return
                del store[item_id]
                self._send(success)
            else:  # GET / HEAD / OPTIONS
                if has_id_param:
                    if item_id not in store:
                        self._send(404)
                        return
                    self._send(success, store[item_id])
                else:
                    # plain and filtered collections (/resource, /resource/by-x/{x}) alike
                    self._send(success, list(store.values()))

        do_GET = do_POST = do_PUT = do_PATCH = do_DELETE = do_HEAD = do_OPTIONS = _handle

    return Handler


def serve(ctx: ToolsContext, bindings: list[Binding],
          auth: AuthSettings | None = None) -> list[ThreadingHTTPServer]:
    """Start one HTTP server per binding (daemon threads); returns the servers."""
    servers: list[ThreadingHTTPServer] = []
    try:
        for binding in bindings:
            service = binding.service
            spec = load_spec(service)
            endpoints = extract_endpoints(spec)
            handler = make_handler(service, spec, endpoints, MockState(), ctx.hints, auth,
                                   binding.prefix)
            try:
                httpd = ThreadingHTTPServer((BIND_ADDRESS, binding.port), handler)
            except OSError as exc:
                raise ToolError(
                    f"cannot listen on {BIND_ADDRESS}:{binding.port} for {service.name}: "
                    f"{exc.strerror or exc}. Is the real service (or another mock) running there? "
                    f"Move the mock with {_override_hint(service)}") from None
            threading.Thread(target=httpd.serve_forever, daemon=True).start()
            servers.append(httpd)
            print(f"[mock] {service.name} listening on http://{BIND_ADDRESS}:{binding.port}"
                  f"{binding.prefix} ({len(endpoints)} endpoints)")
    except ToolError:
        stop(servers)
        raise
    return servers


def stop(servers: list[ThreadingHTTPServer]) -> None:
    for httpd in servers:
        httpd.shutdown()
        httpd.server_close()


def wait_for_interrupt() -> None:
    """Block until Ctrl+C (the servers run on daemon threads)."""
    threading.Event().wait()


def main(argv: list[str] | None = None, environ: dict | None = None) -> int:
    configure_console()
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    add_common_arguments(parser)
    args = parser.parse_args(argv)

    ctx = load_context(args.config, profile=args.profile, environ=environ)
    selected = ctx.select_services(args.service)
    for service in selected:
        if not service.enabled:
            print(f"[mock] {service.name} skipped: {service.skip_reason}")
    enabled = [s for s in selected if s.enabled]
    if not enabled:
        raise ToolError("no service to mock: every selected service is disabled or outside the "
                        f"profile ({ctx.describe_profile()})")

    servers = serve(ctx, plan_bindings(enabled), resolve_auth_settings(ctx))
    # one line that scripts can wait for (e.g. CI: grep "ready" in the redirected output)
    print(f"[mock] ready - {len(servers)} service(s) listening, Ctrl+C to stop", flush=True)
    try:
        wait_for_interrupt()
    except KeyboardInterrupt:
        pass
    finally:
        stop(servers)
    return EXIT_OK


if __name__ == "__main__":
    sys.exit(run_cli(main))
