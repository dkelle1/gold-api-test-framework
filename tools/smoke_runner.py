#!/usr/bin/env python3
"""
Generic OpenAPI-driven smoke & contract runner. Pure Python stdlib — no deps.

Walks every endpoint of every service that is part of the run (service catalog,
narrowed by the customer profile) in natural CRUD order, with real chained data:

  1. authenticates according to the configured mode (default: registers a user
     via the token issuer of the catalog and captures the token)
  2. POSTs example payloads generated from the request schemas
  3. captures created ids and reuses them for GET/{id}, PUT/{id}, DELETE/{id}
  4. resolves cross-service foreign keys at any nesting depth
     (a `parentId` field ← the id of a created `parents` resource)
  5. asserts the response status matches the contract's success code
  6. validates the response body against the contract's response schema
     (field types, unexpected nulls on non-nullable fields)
  7. additionally verifies protected endpoints return 401 without credentials

Every request carries the tenant header and the default / per-service headers
of the catalog and profile.

Usage:
    python3 tools/smoke_runner.py                    # every enabled service
    python3 tools/smoke_runner.py --profile acme     # services of a customer profile (or TEST_PROFILE)
    python3 tools/smoke_runner.py --service billing --service stock,pricing
    python3 tools/smoke_runner.py --list             # show the plan, no requests
    python3 tools/smoke_runner.py --read-only        # GET/HEAD/OPTIONS only, nothing is created
    python3 tools/smoke_runner.py --json out.json    # machine-readable report
    python3 tools/smoke_runner.py --no-auth-checks
    python3 tools/smoke_runner.py --role Admin       # register the smoke user with a role
                                                     # (needed for admin-only endpoints)

Base URLs come from the catalog, the profile and TEST_Services__<Name>__BaseUrl;
authentication from TEST_Authentication__* (see docs/framework/python-tooling.md).
Exit code 0 = all green, 1 = failures, 2 = usage or configuration error.
"""

from __future__ import annotations

import argparse
import json
import sys
import urllib.error
from dataclasses import dataclass, field as dc_field
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from openapi_common import (  # noqa: E402
    DEFAULT_TIMEOUT_SECONDS, EXIT_FAILED, EXIT_OK, READ_ONLY_METHODS, AuthSettings, Endpoint,
    HttpResponse, SecretMasker, Service, ToolError, ToolsContext, add_common_arguments,
    authenticate, configure_console, crud_sort_key, discover_auth_flow, example_body,
    example_param_value, extract_endpoints, find_foreign_keys, find_payload_field, get_at_path,
    http_request as _http_request, is_nullable, load_context, load_spec, merge_headers,
    resolve_auth_settings, resolve_schema, resource_of, run_cli, schema_type, set_at_path,
)

TIMEOUT_SECONDS = DEFAULT_TIMEOUT_SECONDS


def http_request(method: str, url: str, body: dict | None = None,
                 headers: dict[str, str] | None = None) -> HttpResponse:
    return _http_request(method, url, body, headers=headers, timeout=TIMEOUT_SECONDS)


# ──────────────────────────────────────────────────────────────────────────────
# Lightweight response-schema validation
# ──────────────────────────────────────────────────────────────────────────────

_TYPE_CHECKS = {
    "string": lambda v: isinstance(v, str),
    "integer": lambda v: isinstance(v, int) and not isinstance(v, bool),
    "number": lambda v: isinstance(v, (int, float)) and not isinstance(v, bool),
    "boolean": lambda v: isinstance(v, bool),
    "array": lambda v: isinstance(v, list),
    "object": lambda v: isinstance(v, dict),
}


def validate_against_schema(spec: dict, schema: dict | None, value: object,
                            path: str = "$", depth: int = 0) -> list[str]:
    """Best-effort structural validation: types match, non-nullable fields
    are not null, enums hold declared values. Returns a list of violations."""
    problems: list[str] = []
    if schema is None or depth > 8:
        return problems
    nullable = is_nullable(schema)
    schema = resolve_schema(spec, schema) or {}
    stype = schema_type(schema)

    if value is None:
        if not (nullable or is_nullable(schema)):
            problems.append(f"{path}: null but schema is not nullable")
        return problems

    if "enum" in schema and value not in schema["enum"]:
        problems.append(f"{path}: value {value!r} not in enum {schema['enum']}")

    if stype in _TYPE_CHECKS and not _TYPE_CHECKS[stype](value):
        problems.append(
            f"{path}: expected {stype}, got {type(value).__name__} ({value!r})")
        return problems

    if stype == "array" and isinstance(value, list):
        for i, item in enumerate(value[:5]):   # sample first items
            problems += validate_against_schema(
                spec, schema.get("items"), item, f"{path}[{i}]", depth + 1)
    elif (stype == "object" or "properties" in schema) and isinstance(value, dict):
        props = schema.get("properties") or {}
        for name, prop_schema in props.items():
            if name in value:
                problems += validate_against_schema(
                    spec, prop_schema, value[name], f"{path}.{name}", depth + 1)
            elif name in (schema.get("required") or []):
                problems.append(f"{path}.{name}: required property missing")
    return problems


# ──────────────────────────────────────────────────────────────────────────────
# Execution plan & state
# ──────────────────────────────────────────────────────────────────────────────

@dataclass
class CheckResult:
    service: str
    label: str
    passed: bool
    detail: str = ""
    elapsed_ms: int = 0


@dataclass
class SkipResult:
    service: str
    label: str
    reason: str


@dataclass
class RunState:
    ctx: ToolsContext
    masker: SecretMasker = dc_field(default_factory=SecretMasker)
    auth_header: tuple[str, str] | None = None                        # (name, value) or anonymous
    read_only: bool = False
    id_pool: dict[str, object] = dc_field(default_factory=dict)       # resource → created id
    payload_pool: dict[str, dict] = dc_field(default_factory=dict)    # resource → create payload
    results: list[CheckResult] = dc_field(default_factory=list)
    skips: list[SkipResult] = dc_field(default_factory=list)

    def record(self, service: Service, label: str, passed: bool,
               detail: str = "", elapsed_ms: int = 0) -> None:
        detail = self.masker.mask(detail) if detail else ""
        self.results.append(CheckResult(service.name, label, passed, detail, elapsed_ms))
        mark = "\033[32mPASS\033[0m" if passed else "\033[31mFAIL\033[0m"
        line = f"  [{mark}] {label} ({elapsed_ms}ms)"
        if detail and not passed:
            line += f"\n         {detail}"
        print(line)

    def skip(self, service: Service, label: str, reason: str) -> None:
        self.skips.append(SkipResult(service.name, label, reason))
        print(f"  [\033[33mSKIP\033[0m] {label} - {reason}")

    def headers(self, service: Service, endpoint: Endpoint | None = None,
                authenticated: bool = True) -> dict[str, str]:
        """Tenant + default + per-service headers, plus the credential when the
        contract protects the operation."""
        headers = self.ctx.headers_for(service)
        if (authenticated and self.auth_header is not None
                and (endpoint is None or endpoint.requires_auth)):
            headers = merge_headers(headers, dict([self.auth_header]))
        return headers


def resolve_path(endpoint: Endpoint, spec: dict, state: RunState) -> tuple[str, list[str]]:
    """Substitute path params from captured ids / payload fields / examples.
    Returns the path and the names of parameters that had to fall back on a
    schema-derived example (no real data known for them)."""
    path = endpoint.path
    resource = resource_of(endpoint.path)
    payload = state.payload_pool.get(resource, {})
    guessed: list[str] = []
    for param in endpoint.path_params:
        name = param["name"]
        placeholder = "{" + name + "}"
        if name.lower() == "id" and resource in state.id_pool:
            value = state.id_pool[resource]
        else:
            field = find_payload_field(name, payload)
            if field is not None:
                value = get_at_path(payload, field)
            else:
                value = example_param_value(spec, param, state.ctx.hints)
                declared = resolve_schema(spec, param.get("schema")) or {}
                if not any(k in declared for k in ("enum", "const", "default", "example")):
                    guessed.append(name)
        path = path.replace(placeholder, str(value))
    return path, guessed


def prepare_body(endpoint: Endpoint, spec: dict, state: RunState) -> dict | None:
    body = example_body(spec, endpoint, state.ctx.hints)
    if body is None:
        return None
    for path, _, pool in find_foreign_keys(body):
        if pool in state.id_pool:
            set_at_path(body, path, state.id_pool[pool])
    return body


def acquire_credentials(state: RunState, settings: AuthSettings, role: str | None = None) -> bool:
    """Authenticate according to the configured mode and remember the header.
    Token requests (session token, OAuth2) are recorded as a check of the run."""
    outcome = authenticate(state.ctx, settings, state.masker, role=role,
                           user_prefix="smoke", timeout=TIMEOUT_SECONDS)
    if outcome.requested and outcome.service is not None:
        state.record(outcome.service, outcome.label, outcome.ok, outcome.detail, outcome.elapsed_ms)
    elif outcome.requested:
        mark = "\033[32mPASS\033[0m" if outcome.ok else "\033[31mFAIL\033[0m"
        print(f"  [{mark}] {outcome.label} ({outcome.elapsed_ms}ms)"
              + (f"\n         {outcome.detail}" if outcome.detail and not outcome.ok else ""))
        state.results.append(CheckResult("(authentication)", outcome.label, outcome.ok,
                                         outcome.detail, outcome.elapsed_ms))
    else:
        print(f"  {outcome.label}")
    state.auth_header = outcome.header
    return outcome.ok


def run_endpoint(service: Service, spec: dict, endpoint: Endpoint,
                 state: RunState, auth_checks: bool,
                 create_endpoint: Endpoint | None = None) -> None:
    resource = resource_of(endpoint.path)

    # DELETE must not consume the pooled id — other services may still
    # reference it (a foreign key in a later payload). Create a fresh victim to delete.
    if (endpoint.method == "DELETE" and create_endpoint is not None
            and resource in state.id_pool):
        victim_body = prepare_body(create_endpoint, spec, state)
        try:
            victim = http_request(
                "POST", service.base_url + create_endpoint.path, victim_body,
                state.headers(service, create_endpoint))
            if victim.status == (create_endpoint.success_status or 201) \
                    and isinstance(victim.body, dict) and "id" in victim.body:
                pooled = state.id_pool[resource]
                state.id_pool[resource] = victim.body["id"]
                try:
                    _execute(service, spec, endpoint, state, auth_checks)
                finally:
                    state.id_pool[resource] = pooled
                return
        except (urllib.error.URLError, OSError):
            pass  # fall through and delete the pooled id as a last resort

    _execute(service, spec, endpoint, state, auth_checks)


def _first_item(body: object) -> dict | None:
    """The first element of a list response (or of the first list inside a paged envelope)."""
    if isinstance(body, dict):
        body = next((v for v in body.values()
                     if isinstance(v, list) and v and isinstance(v[0], dict)), None)
    if isinstance(body, list) and body and isinstance(body[0], dict):
        return body[0]
    return None


def _execute(service: Service, spec: dict, endpoint: Endpoint,
             state: RunState, auth_checks: bool) -> None:
    resource = resource_of(endpoint.path)
    path, guessed = resolve_path(endpoint, spec, state)
    expected = endpoint.success_status or 200
    label = f"{endpoint.method} {path} → {expected}"

    if state.read_only and guessed:
        # nothing was created in a read-only run: without existing data to
        # address the resource the call would only produce a meaningless 404
        state.skip(service, f"{endpoint.method} {endpoint.path}",
                   f"read-only run found no existing data for path parameter(s) {', '.join(guessed)}")
        return

    body = prepare_body(endpoint, spec, state)
    url = service.base_url + path

    try:
        resp = http_request(endpoint.method, url, body, state.headers(service, endpoint))
    except (urllib.error.URLError, OSError) as exc:
        state.record(service, label, False, f"unreachable: {exc}")
        return

    status_ok = resp.status == expected
    detail = "" if status_ok else f"got HTTP {resp.status}: {resp.raw[:300]}"
    state.record(service, label, status_ok, detail, resp.elapsed_ms)

    # contract validation against the declared response schema
    schema = endpoint.responses.get(expected)
    if status_ok and schema is not None and resp.body is not None:
        problems = validate_against_schema(spec, schema, resp.body)
        state.record(service, f"{endpoint.method} {path} matches response schema",
                     not problems, "; ".join(problems[:5]), resp.elapsed_ms)

    # capture created resource for downstream id-based endpoints
    if status_ok and endpoint.method == "POST" and isinstance(resp.body, dict):
        if "id" in resp.body:
            state.id_pool[resource] = resp.body["id"]
        if body:
            state.payload_pool[resource] = body

    # read-only runs create nothing: address detail endpoints with existing data
    # taken from collection responses (never done in a normal run, where updates
    # and deletes must only touch data the run created itself)
    if state.read_only and status_ok and endpoint.method == "GET" and not endpoint.path_params:
        item = _first_item(resp.body)
        if item is not None:
            if "id" in item:
                state.id_pool.setdefault(resource, item["id"])
            state.payload_pool.setdefault(resource, item)

    # negative check: protected endpoints must reject anonymous calls
    if (auth_checks and endpoint.requires_auth and endpoint.method == "GET"
            and state.auth_header is not None):
        try:
            anon = http_request(endpoint.method, url, None,
                                state.headers(service, endpoint, authenticated=False))
            state.record(service, f"{endpoint.method} {path} without token → 401",
                         anon.status == 401,
                         "" if anon.status == 401 else f"got HTTP {anon.status}",
                         anon.elapsed_ms)
        except (urllib.error.URLError, OSError) as exc:
            state.record(service, f"{endpoint.method} {path} without token → 401",
                         False, f"unreachable: {exc}")


# ──────────────────────────────────────────────────────────────────────────────
# Plan
# ──────────────────────────────────────────────────────────────────────────────

@dataclass
class PlannedService:
    service: Service
    spec: dict | None = None
    endpoints: list[Endpoint] = dc_field(default_factory=list)
    skip_reason: str = ""          # whole service is not exercised

    def executed(self, read_only: bool) -> list[Endpoint]:
        if self.skip_reason:
            return []
        return [ep for ep in self.endpoints
                if not read_only or ep.method in READ_ONLY_METHODS]


def build_plan(ctx: ToolsContext, selectors: list[str]) -> list[PlannedService]:
    """Selected services in catalog order: enabled ones with their endpoints in
    CRUD order, the others with the reason they are skipped."""
    plan: list[PlannedService] = []
    for service in ctx.select_services(selectors):
        if not service.enabled:
            plan.append(PlannedService(service, skip_reason=service.skip_reason))
            continue
        spec = load_spec(service)
        entry = PlannedService(service, spec, sorted(extract_endpoints(spec), key=crud_sort_key))
        if service.is_auth_issuer and not selectors:
            entry.skip_reason = ("token issuer - not exercised as a regular service "
                                 "(select it with --service to run its endpoints)")
        plan.append(entry)
    return plan


def _title(service: Service) -> str:
    version = f" v{service.version}" if service.version else ""
    return f"{service.name}{version}"


def print_plan(ctx: ToolsContext, plan: list[PlannedService], read_only: bool) -> None:
    if ctx.profile_name:
        print(f"Profile: {ctx.describe_profile()}")
    for entry in plan:
        service = entry.service
        if not service.enabled:
            print(f"{_title(service)} - skipped: {entry.skip_reason}")
            continue
        print(f"{_title(service)} ({service.base_url}) - {len(entry.endpoints)} endpoints:")
        for note in service.notes:
            print(f"  note: {note}")
        if entry.skip_reason:
            print(f"  note: {entry.skip_reason}")
        for ep in entry.endpoints:
            auth = "auth" if ep.requires_auth else "anon"
            skipped = "  (skipped: read-only run)" \
                if read_only and ep.method not in READ_ONLY_METHODS else ""
            print(f"  {ep.method:<6} {ep.path:<40} [{auth}] expect {ep.success_status}{skipped}")


def _session_token_writes(ctx: ToolsContext) -> bool:
    """True when acquiring a session token would send a register/login request."""
    issuer = ctx.auth_issuer()
    if issuer is None or issuer.contract_path is None:
        return False
    spec = load_spec(issuer)
    flow = discover_auth_flow(spec, extract_endpoints(spec))
    return (flow.register_endpoint or flow.login_endpoint) is not None


def main(argv: list[str] | None = None, environ: dict | None = None) -> int:
    configure_console()
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    add_common_arguments(parser)
    parser.add_argument("--list", action="store_true",
                        help="print the execution plan without sending requests")
    parser.add_argument("--read-only", action="store_true",
                        help="send only GET/HEAD/OPTIONS requests; other operations are "
                             "reported as skipped")
    parser.add_argument("--json", metavar="FILE",
                        help="write a machine-readable JSON report")
    parser.add_argument("--no-auth-checks", action="store_true",
                        help="skip the anonymous-401 negative checks")
    parser.add_argument("--role", default=None,
                        help="role for the registered smoke user, e.g. Admin "
                             "(default: env SMOKE_ROLE, else the schema example)")
    args = parser.parse_args(argv)

    ctx = load_context(args.config, profile=args.profile, environ=environ)
    plan = build_plan(ctx, args.service)

    if args.list:
        print_plan(ctx, plan, args.read_only)
        return EXIT_OK

    ctx.require_base_urls(entry.service for entry in plan if entry.service.enabled)
    settings = resolve_auth_settings(ctx)
    state = RunState(ctx=ctx, read_only=args.read_only)
    needs_credentials = settings.mode != "None" and any(
        ep.requires_auth for entry in plan for ep in entry.executed(args.read_only))

    if (needs_credentials and args.read_only and settings.mode == "SessionToken"
            and _session_token_writes(ctx)):
        raise ToolError(
            "--read-only cannot be combined with authentication mode SessionToken: acquiring a "
            "session token registers a user, which is a write. Use a credential that exists "
            "already - TEST_Authentication__Mode=StaticToken with TEST_Authentication__Token, "
            "OAuth2ClientCredentials or ApiKey - or TEST_Authentication__Mode=None to call only "
            "what works anonymously.")

    print("-- smoke run " + "-" * 46)
    if ctx.profile_name:
        print(f"  profile: {ctx.describe_profile()}")
    if ctx.tenant_value:
        print(f"  tenant: {ctx.tenant_header}: {ctx.tenant_value}")
    if args.read_only:
        print("  read-only: only GET/HEAD/OPTIONS requests are sent")
    print(f"  authentication: {settings.describe()}")

    role = args.role or ctx.env.get("SMOKE_ROLE")
    if needs_credentials and not acquire_credentials(state, settings, role):
        print("\ncannot authenticate - aborting (is the token issuer running?)")
        _summarize(state, plan, settings, args.json)
        return EXIT_FAILED

    for entry in plan:
        service = entry.service
        if not service.enabled:
            print(f"\n{_title(service)} - skipped: {entry.skip_reason}")
            continue
        if entry.skip_reason:
            continue  # token issuer: its register/login is exercised by the token acquisition
        print(f"\n{_title(service)} @ {service.base_url}")
        for note in service.notes:
            print(f"  note: {note}")
        for endpoint in entry.endpoints:
            if args.read_only and endpoint.method not in READ_ONLY_METHODS:
                state.skip(service, f"{endpoint.method} {endpoint.path}", "read-only run")
                continue
            create_ep = next(
                (e for e in entry.endpoints if e.method == "POST"
                 and resource_of(e.path) == resource_of(endpoint.path)), None)
            run_endpoint(service, entry.spec, endpoint, state,
                         auth_checks=not args.no_auth_checks,
                         create_endpoint=create_ep)

    return _summarize(state, plan, settings, args.json)


def _summarize(state: RunState, plan: list[PlannedService], settings: AuthSettings,
               json_file: str | None) -> int:
    passed = sum(1 for r in state.results if r.passed)
    failed = len(state.results) - passed
    skipped_services = [entry for entry in plan if not entry.service.enabled]
    print("\n-- summary " + "-" * 48)
    line = f"  {passed} passed, {failed} failed, {len(state.results)} total"
    if state.skips:
        line += f", {len(state.skips)} skipped"
    print(line)
    if skipped_services:
        names = ", ".join(entry.service.name for entry in skipped_services)
        print(f"  services not part of the run: {names}")

    if json_file:
        ctx = state.ctx
        report = {
            "passed": passed,
            "failed": failed,
            "skipped": len(state.skips),
            "profile": ctx.profile_name or None,
            "readOnly": state.read_only,
            "authentication": settings.mode,
            "tenant": ({"header": ctx.tenant_header, "value": ctx.tenant_value}
                       if ctx.tenant_value else None),
            "services": [
                {"service": entry.service.name,
                 "baseUrl": entry.service.base_url,
                 "version": entry.service.version or None,
                 "status": ("skipped" if not entry.service.enabled
                            else "token-issuer" if entry.skip_reason else "run"),
                 "reason": entry.skip_reason or None}
                for entry in plan],
            "checks": [vars(r) for r in state.results],
            "skips": [vars(s) for s in state.skips],
        }
        # the report is uploaded as a CI artifact: no credential may travel with it
        Path(json_file).parent.mkdir(parents=True, exist_ok=True)
        Path(json_file).write_text(
            json.dumps(state.masker.mask_json(report), indent=2), encoding="utf-8")
        print(f"  report written to {json_file}")

    return EXIT_FAILED if failed else EXIT_OK


if __name__ == "__main__":
    sys.exit(run_cli(main))
