#!/usr/bin/env python3
"""
Contract drift check: committed OpenAPI contracts vs the live documents of the
running services. Pure Python stdlib - no deps.

For every service that is part of the run (service catalog, narrowed by the
customer profile) the live OpenAPI document is fetched from {BaseUrl}{SpecPath}
and compared structurally with the committed contract of the service's
configured version. Differences are classified:

  breaking      operation removed; response status removed; response property
                removed or retyped; request property / parameter removed or
                retyped; new required request property / parameter / body;
                enum value removed (response) or enum restriction added
                (request); authentication requirement added
  non-breaking  operation added; optional request property / parameter added;
                response property or status added; enum value added; something
                no longer required; format / nullability changed; auth removed

Descriptions, summaries, examples, tags and operation ids are ignored.
The committed contract is curated and stays untouched: use --save-live to get
the fetched documents for a manual review.

Usage:
    python3 tools/contract_drift.py                      # every enabled service
    python3 tools/contract_drift.py --profile acme       # services of a customer profile
    python3 tools/contract_drift.py --service billing --service stock
    python3 tools/contract_drift.py --fail-on any        # breaking (default) | any | none
    python3 tools/contract_drift.py --save-live live-specs --json drift.json
    python3 tools/contract_drift.py --allow-unreachable  # a service that is down is not an error

Output: <reports>/contract-drift.md plus a console summary per service.
Exit code 0 = no drift at the --fail-on level, 1 = drift, 2 = usage /
configuration error or a live document that could not be fetched.
"""

from __future__ import annotations

import argparse
import json
import sys
import urllib.error
import urllib.request
from dataclasses import dataclass, field
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from openapi_common import (  # noqa: E402
    DEFAULT_TIMEOUT_SECONDS, EXIT_FAILED, EXIT_OK, EXIT_USAGE, HTTP_METHODS, SecretMasker,
    Service, ToolError, ToolsContext, add_common_arguments, authenticate, configure_console,
    display_path, is_nullable, load_context, load_spec, merge_headers, open_url,
    operation_requires_auth, parse_openapi_json, resolve_auth_settings, resolve_ref,
    resolve_schema, run_cli, schema_type,
)

BREAKING = "breaking"
NON_BREAKING = "non-breaking"
REPORT_FILE = "contract-drift.md"


# ──────────────────────────────────────────────────────────────────────────────
# Findings
# ──────────────────────────────────────────────────────────────────────────────

@dataclass(frozen=True)
class Finding:
    severity: str        # BREAKING | NON_BREAKING
    method: str          # upper-case HTTP method
    path: str            # path template as written in the committed contract (live for new operations)
    kind: str            # e.g. "response property removed"
    detail: str = ""     # where / what, e.g. "response 200: customer.email"

    @property
    def operation(self) -> str:
        return f"{self.method} {self.path}"

    def sort_key(self) -> tuple:
        method_rank = HTTP_METHODS.index(self.method.lower()) \
            if self.method.lower() in HTTP_METHODS else len(HTTP_METHODS)
        return (0 if self.severity == BREAKING else 1, self.path.lower(), method_rank,
                self.kind, self.detail)

    def text(self) -> str:
        return f"{self.operation} - {self.kind}" + (f": {self.detail}" if self.detail else "")


class _Collector:
    """Findings of one operation."""

    def __init__(self, method: str, path: str, sink: list[Finding]):
        self._method, self._path, self._sink = method, path, sink

    def breaking(self, kind: str, detail: str = "") -> None:
        self._sink.append(Finding(BREAKING, self._method, self._path, kind, detail))

    def info(self, kind: str, detail: str = "") -> None:
        self._sink.append(Finding(NON_BREAKING, self._method, self._path, kind, detail))


# ──────────────────────────────────────────────────────────────────────────────
# Schema flattening ($ref resolved, cycles guarded)
# ──────────────────────────────────────────────────────────────────────────────

@dataclass(frozen=True)
class Node:
    """What the comparison looks at for one schema location."""
    type: str | None
    format: str = ""
    enum: tuple | None = None
    nullable: bool = False
    required: bool = False


_MAX_DEPTH = 24


def _inferred_type(schema: dict) -> str | None:
    declared = schema_type(schema)
    if declared:
        return declared
    if "properties" in schema or isinstance(schema.get("additionalProperties"), dict):
        return "object"
    if "items" in schema:
        return "array"
    return None


def flatten_schema(spec: dict, schema: object, path: str = "", required: bool = False,
                   _refs: frozenset = frozenset(), _out: dict[str, Node] | None = None,
                   _depth: int = 0) -> dict[str, Node]:
    """{location: Node} of a schema and everything below it. Locations look like
    "" (the schema itself), "customer.email", "items[].sku", "labels{*}".
    References are resolved; a reference that is already being expanded (a
    recursive schema) ends the branch instead of looping."""
    out = {} if _out is None else _out
    nullable = False

    # follow references and single-alternative wrappers down to a concrete schema
    for _ in range(64):
        if not isinstance(schema, dict):
            schema = {}
            break
        if "$ref" in schema:
            ref = schema["$ref"]
            if ref in _refs:
                out[path] = Node("object", nullable=nullable, required=required)
                return out
            _refs = _refs | {ref}
            try:
                schema = resolve_ref(spec, ref)
            except ToolError:
                out[path] = Node(f"unresolved reference {ref}", nullable=nullable, required=required)
                return out
            continue
        nullable = nullable or is_nullable(schema)
        options = schema.get("oneOf") or schema.get("anyOf")
        if options:
            concrete = [o for o in options if not (isinstance(o, dict) and o.get("type") == "null")]
            if len(concrete) == 1:
                schema = concrete[0]
                continue
        if schema.get("allOf"):
            merged = resolve_schema(spec, {k: v for k, v in schema.items()
                                           if k not in ("oneOf", "anyOf")}) or {}
            schema = {k: v for k, v in merged.items() if k != "allOf"}
            continue
        break

    alternatives = [o for o in (schema.get("oneOf") or schema.get("anyOf") or [])
                    if not (isinstance(o, dict) and o.get("type") == "null")]
    if len(alternatives) > 1:
        # several alternatives: compare the set of their types, expand each one
        resolved = [resolve_schema(spec, o) or {} for o in alternatives]
        label = "|".join(sorted({_inferred_type(r) or "any" for r in resolved}))
        out[path] = Node(label, nullable=nullable, required=required)
        if _depth < _MAX_DEPTH:
            for option in alternatives:
                nested: dict[str, Node] = {}
                flatten_schema(spec, option, path, required, _refs, nested, _depth + 1)
                for location, node in nested.items():
                    if location != path:
                        out.setdefault(location, node)
        return out

    stype = _inferred_type(schema)
    enum = schema.get("enum")
    out[path] = Node(
        type=stype,
        format=str(schema.get("format") or ""),
        enum=tuple(v for v in enum if v is not None) if isinstance(enum, list) else None,
        nullable=nullable,
        required=required)

    if _depth >= _MAX_DEPTH:
        return out
    if stype == "object":
        required_names = schema.get("required") or []
        for name, prop in (schema.get("properties") or {}).items():
            flatten_schema(spec, prop, f"{path}.{name}" if path else str(name),
                           name in required_names, _refs, out, _depth + 1)
        extra = schema.get("additionalProperties")
        if isinstance(extra, dict):
            flatten_schema(spec, extra, path + "{*}", False, _refs, out, _depth + 1)
    elif stype == "array" and "items" in schema:
        flatten_schema(spec, schema.get("items"), path + "[]", False, _refs, out, _depth + 1)
    return out


def _is_below(location: str, ancestors: list[str]) -> bool:
    """True when the location lies inside one of the given subtrees ("" = the whole schema)."""
    return any(location != a and (a == "" or (
        location.startswith(a) and location[len(a):len(a) + 1] in (".", "[", "{")))
        for a in ancestors)


def _values(values: set) -> str:
    return ", ".join(sorted(json.dumps(v) for v in values))


def compare_schemas(committed: dict[str, Node], live: dict[str, Node], request: bool,
                    where: str, found: _Collector) -> None:
    """Compare two flattened schemas. `request` selects the direction of the
    rules: a request must stay acceptable, a response must stay as promised."""
    side = "request" if request else "response"

    def at(location: str) -> str:
        return f"{where}: {location}" if location else where

    handled: list[str] = []      # locations whose subtree was reported as a whole
    for location in sorted(committed):
        if _is_below(location, handled):
            continue
        old = committed[location]
        new = live.get(location)
        if new is None:
            handled.append(location)
            found.breaking(f"{side} property removed", at(location))
            continue
        if old.type and new.type and old.type != new.type:
            handled.append(location)
            found.breaking(f"{side} property type changed", f"{at(location)} ({old.type} -> {new.type})")
            continue
        if old.format != new.format:
            found.info(f"{side} property format changed",
                       f"{at(location)} ({old.format or 'none'} -> {new.format or 'none'})")
        if old.nullable != new.nullable:
            found.info(f"{side} property nullability changed",
                       f"{at(location)} (nullable {str(old.nullable).lower()} -> "
                       f"{str(new.nullable).lower()})")
        if location and old.required != new.required:
            if request and new.required:
                found.breaking("request property became required", at(location))
            elif request:
                found.info("request property no longer required", at(location))
            else:
                found.info("response property required changed",
                           f"{at(location)} ({str(old.required).lower()} -> "
                           f"{str(new.required).lower()})")
        _compare_enums(old, new, request, at(location), found)

    for location in sorted(live):
        if location in committed or _is_below(location, handled):
            continue
        handled.append(location)             # report the top of an added subtree only
        if not request:
            found.info("response property added", at(location))
        elif live[location].required:
            found.breaking("new required request property", at(location))
        else:
            found.info("optional request property added", at(location))


def _compare_enums(old: Node, new: Node, request: bool, where: str, found: _Collector) -> None:
    if old.enum is None and new.enum is None:
        return
    side = "request" if request else "response"
    if old.enum is None:
        if request:
            found.breaking("request enum restriction added", f"{where} (now only {_values(set(new.enum))})")
        else:
            found.info("response enum declared", f"{where} ({_values(set(new.enum))})")
        return
    if new.enum is None:
        found.info(f"{side} enum restriction removed", where)
        return
    removed = set(old.enum) - set(new.enum)
    added = set(new.enum) - set(old.enum)
    if removed:
        found.breaking(f"{side} enum value removed", f"{where} ({_values(removed)})")
    if added:
        found.info(f"{side} enum value added", f"{where} ({_values(added)})")


# ──────────────────────────────────────────────────────────────────────────────
# Operations
# ──────────────────────────────────────────────────────────────────────────────

def _path_key(path: str) -> str:
    """Operations are matched by path template with parameter names ignored and
    literal segments compared case-insensitively: /Items/{itemId} == /items/{id}."""
    segments = [("{}" if s.startswith("{") and s.endswith("}") else s.lower())
                for s in path.strip("/").split("/")]
    return "/" + "/".join(segments)


def _path_param_names(path: str) -> list[str]:
    return [s[1:-1] for s in path.strip("/").split("/") if s.startswith("{") and s.endswith("}")]


def _literal_spelling(path: str) -> str:
    return "/".join("{}" if s.startswith("{") else s for s in path.strip("/").split("/"))


def index_operations(spec: dict) -> dict[tuple[str, str], tuple[str, dict, dict]]:
    """{(method, path key): (path as written, path item, operation)}"""
    operations: dict[tuple[str, str], tuple[str, dict, dict]] = {}
    for path, item in (spec.get("paths") or {}).items():
        if not isinstance(item, dict):
            continue
        for method in HTTP_METHODS:
            if isinstance(item.get(method), dict):
                operations[(method, _path_key(path))] = (path, item, item[method])
    return operations


def _resolved(spec: dict, node: object) -> dict:
    """An object with a top-level $ref followed (parameters, request bodies, responses)."""
    for _ in range(16):
        if isinstance(node, dict) and "$ref" in node:
            try:
                node = resolve_ref(spec, node["$ref"])
            except ToolError:
                return {}
        else:
            break
    return node if isinstance(node, dict) else {}


def _parameters(spec: dict, path: str, item: dict, operation: dict) -> dict[tuple[str, str], dict]:
    """{(location, name): parameter}; operation-level parameters override the
    path-level ones. Path parameters are keyed by position, header names in lower case."""
    path_names = _path_param_names(path)
    merged: dict[tuple[str, str], dict] = {}
    for raw in list(item.get("parameters") or []) + list(operation.get("parameters") or []):
        param = _resolved(spec, raw)
        location, name = str(param.get("in") or ""), str(param.get("name") or "")
        if not location or not name:
            continue
        if location == "path":
            key = ("path", f"#{path_names.index(name) + 1}" if name in path_names else name)
        elif location == "header":
            key = ("header", name.lower())
        else:
            key = (location, name)
        merged[key] = param
    return merged


def _describe_param(key: tuple[str, str], param: dict) -> str:
    return f"{key[0]} parameter '{param.get('name')}'"


def _is_required(param: dict) -> bool:
    return bool(param.get("required")) or param.get("in") == "path"


def _json_like(media_type: str) -> bool:
    return "json" in media_type.lower()


def _pick_media(content: object) -> tuple[str, dict | None]:
    """(media type, schema) of the representation to compare: application/json,
    else another JSON media type, else the first one. ("", None) without content."""
    if not isinstance(content, dict) or not content:
        return "", None
    names = list(content)
    chosen = ("application/json" if "application/json" in content
              else next((n for n in names if _json_like(n)), names[0]))
    media = content.get(chosen)
    schema = media.get("schema") if isinstance(media, dict) else None
    return chosen, schema if isinstance(schema, dict) else None


def _same_media(a: str, b: str) -> bool:
    return a == b or (_json_like(a) and _json_like(b))


def compare_operation(committed_spec: dict, live_spec: dict,
                      committed: tuple[str, dict, dict], live: tuple[str, dict, dict],
                      found: _Collector) -> None:
    c_path, c_item, c_op = committed
    l_path, l_item, l_op = live

    if _literal_spelling(c_path) != _literal_spelling(l_path):
        found.info("path spelling changed", f"live document: {l_path}")

    # ── security ──
    c_auth = operation_requires_auth(committed_spec, c_op)
    l_auth = operation_requires_auth(live_spec, l_op)
    if l_auth and not c_auth:
        found.breaking("authentication requirement added")
    elif c_auth and not l_auth:
        found.info("authentication requirement removed")

    # ── parameters ──
    c_params = _parameters(committed_spec, c_path, c_item, c_op)
    l_params = _parameters(live_spec, l_path, l_item, l_op)
    for key in sorted(c_params):
        old = c_params[key]
        if key not in l_params:
            found.breaking("request parameter removed", _describe_param(key, old))
            continue
        new = l_params[key]
        where = _describe_param(key, old)
        if _is_required(new) and not _is_required(old):
            found.breaking("request parameter became required", where)
        elif _is_required(old) and not _is_required(new):
            found.info("request parameter no longer required", where)
        compare_schemas(flatten_schema(committed_spec, old.get("schema") or {}),
                        flatten_schema(live_spec, new.get("schema") or {}),
                        True, where, found)
    for key in sorted(l_params):
        if key not in c_params:
            new = l_params[key]
            if _is_required(new):
                found.breaking("new required request parameter", _describe_param(key, new))
            else:
                found.info("optional request parameter added", _describe_param(key, new))

    # ── request body ──
    c_body = _resolved(committed_spec, c_op.get("requestBody"))
    l_body = _resolved(live_spec, l_op.get("requestBody"))
    c_media, c_schema = _pick_media(c_body.get("content"))
    l_media, l_schema = _pick_media(l_body.get("content"))
    if c_media and not l_media:
        found.breaking("request body removed")
    elif l_media and not c_media:
        if l_body.get("required"):
            found.breaking("new required request body", l_media)
        else:
            found.info("optional request body added", l_media)
    elif c_media and l_media:
        if not _same_media(c_media, l_media):
            found.breaking("request content type changed", f"{c_media} -> {l_media}")
        else:
            if l_body.get("required") and not c_body.get("required"):
                found.breaking("request body became required")
            elif c_body.get("required") and not l_body.get("required"):
                found.info("request body no longer required")
            if c_schema is not None and l_schema is not None:
                compare_schemas(flatten_schema(committed_spec, c_schema),
                                flatten_schema(live_spec, l_schema), True, "request body", found)
            elif c_schema is not None:
                found.breaking("request body schema removed")
            elif l_schema is not None:
                found.info("request body schema added")

    # ── responses ──
    c_responses = {str(code).upper(): resp for code, resp in (c_op.get("responses") or {}).items()}
    l_responses = {str(code).upper(): resp for code, resp in (l_op.get("responses") or {}).items()}
    for status in sorted(c_responses):
        if status not in l_responses:
            found.breaking("response status removed", status.lower() if status == "DEFAULT" else status)
            continue
        _, old_schema = _pick_media(_resolved(committed_spec, c_responses[status]).get("content"))
        _, new_schema = _pick_media(_resolved(live_spec, l_responses[status]).get("content"))
        where = f"response {status.lower() if status == 'DEFAULT' else status}"
        if old_schema is not None and new_schema is not None:
            compare_schemas(flatten_schema(committed_spec, old_schema),
                            flatten_schema(live_spec, new_schema), False, where, found)
        elif old_schema is not None:
            found.breaking("response body schema removed", where)
        elif new_schema is not None:
            found.info("response body schema added", where)
    for status in sorted(l_responses):
        if status not in c_responses:
            found.info("response status added", status.lower() if status == "DEFAULT" else status)


def compare_specs(committed: dict, live: dict) -> list[Finding]:
    """Structural differences between a committed contract and a live document,
    in a deterministic order (breaking first, then by path and method)."""
    findings: list[Finding] = []
    c_ops = index_operations(committed)
    l_ops = index_operations(live)
    for key in c_ops:
        method, c_path = key[0].upper(), c_ops[key][0]
        collector = _Collector(method, c_path, findings)
        if key not in l_ops:
            collector.breaking("operation removed")
        else:
            compare_operation(committed, live, c_ops[key], l_ops[key], collector)
    for key in l_ops:
        if key not in c_ops:
            _Collector(key[0].upper(), l_ops[key][0], findings).info("operation added")
    return sorted(set(findings), key=Finding.sort_key)


# ──────────────────────────────────────────────────────────────────────────────
# Live documents
# ──────────────────────────────────────────────────────────────────────────────

class FetchError(Exception):
    """The live document of a service could not be obtained."""


def live_spec_url(service: Service) -> str:
    if service.spec_path.lower().startswith(("http://", "https://")):
        return service.spec_path
    return service.base_url.rstrip("/") + "/" + service.spec_path.lstrip("/")


def fetch_live_spec(ctx: ToolsContext, service: Service,
                    auth_header: tuple[str, str] | None = None,
                    timeout: float = DEFAULT_TIMEOUT_SECONDS) -> dict:
    url = live_spec_url(service)
    headers = merge_headers({"Accept": "application/json"}, ctx.headers_for(service),
                            dict([auth_header]) if auth_header else None)
    request = urllib.request.Request(url, headers=headers)
    try:
        with open_url(request, timeout) as response:
            text = response.read().decode("utf-8", errors="replace")
    except urllib.error.HTTPError as exc:
        raise FetchError(f"HTTP {exc.code} from {url}") from None
    except (urllib.error.URLError, OSError) as exc:
        raise FetchError(f"{url} unreachable: {getattr(exc, 'reason', exc)}") from None
    try:
        return parse_openapi_json(text, f"live document {url}")
    except ToolError as exc:
        raise FetchError(str(exc)) from None


def _optional_credentials(ctx: ToolsContext, masker: SecretMasker) -> tuple[str, str] | None:
    """Live documents are usually public. A credential is sent only when one
    exists already (static token, API key, client credentials) - the check never
    registers a user."""
    settings = resolve_auth_settings(ctx)
    if settings.mode not in ("StaticToken", "ApiKey", "OAuth2ClientCredentials"):
        return None
    try:
        outcome = authenticate(ctx, settings, masker)
    except ToolError as exc:
        print(f"note: fetching live documents without credentials ({exc})")
        return None
    if not outcome.ok:
        print(f"note: fetching live documents without credentials ({outcome.label}: {outcome.detail})")
        return None
    return outcome.header


# ──────────────────────────────────────────────────────────────────────────────
# Run + reports
# ──────────────────────────────────────────────────────────────────────────────

@dataclass
class ServiceResult:
    service: Service
    status: str                      # compared | skipped | unreachable
    message: str = ""                # skip reason / fetch error
    url: str = ""
    contract: str = ""
    findings: list[Finding] = field(default_factory=list)

    @property
    def breaking(self) -> list[Finding]:
        return [f for f in self.findings if f.severity == BREAKING]

    @property
    def non_breaking(self) -> list[Finding]:
        return [f for f in self.findings if f.severity == NON_BREAKING]


def _relative(path: Path, base: Path) -> str:
    try:
        return path.relative_to(base).as_posix()
    except ValueError:
        return path.as_posix()


def check_services(ctx: ToolsContext, services: list[Service],
                   auth_header: tuple[str, str] | None = None,
                   save_live: Path | None = None) -> list[ServiceResult]:
    results: list[ServiceResult] = []
    contracts = {s.contract_path for s in ctx.services.values() if s.contract_path}
    for service in services:
        if not service.enabled:
            results.append(ServiceResult(service, "skipped", service.skip_reason))
            continue
        committed = load_spec(service)
        result = ServiceResult(service, "compared", url=live_spec_url(service),
                               contract=_relative(service.contract_path, ctx.config.directory))
        try:
            live = fetch_live_spec(ctx, service, auth_header)
        except FetchError as exc:
            result.status, result.message = "unreachable", str(exc)
            results.append(result)
            continue
        if save_live is not None:
            target = (save_live / f"{service.key}.live.json").resolve()
            if target in contracts:
                raise ToolError(f"--save-live would overwrite the committed contract {target} - "
                                "choose another directory")
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_text(json.dumps(live, indent=2) + "\n", encoding="utf-8")
        result.findings = compare_specs(committed, live)
        results.append(result)
    return results


def _title(service: Service) -> str:
    return f"{service.name} v{service.version}" if service.version else service.name


def render_markdown(ctx: ToolsContext, results: list[ServiceResult]) -> str:
    lines = [
        "# Contract drift report",
        "",
        "Committed contract (what tests and consumers rely on) compared with the live OpenAPI "
        "document of each service.",
        "",
        f"- Profile: {ctx.describe_profile()}",
        f"- Breaking differences: {sum(len(r.breaking) for r in results)}",
        f"- Non-breaking differences: {sum(len(r.non_breaking) for r in results)}",
        "",
        "| Service | Result | Breaking | Non-breaking | Live document |",
        "|---------|--------|---------:|-------------:|---------------|",
    ]
    for r in results:
        if r.status == "compared":
            outcome = "drift" if r.findings else "in sync"
            lines.append(f"| {_title(r.service)} | {outcome} | {len(r.breaking)} | "
                         f"{len(r.non_breaking)} | {r.url} |")
        else:
            lines.append(f"| {_title(r.service)} | {r.status}: {r.message} | - | - | {r.url or '-'} |")

    for r in results:
        if r.status != "compared":
            continue
        lines += ["", f"## {_title(r.service)}", "",
                  f"Contract: `{r.contract}` - live: {r.url}", ""]
        if not r.findings:
            lines.append("No structural differences.")
            continue
        for heading, group in (("Breaking", r.breaking), ("Non-breaking", r.non_breaking)):
            if not group:
                continue
            lines += [f"### {heading} ({len(group)})", ""]
            lines += [f"- `{f.operation}` - {f.kind}" + (f": {f.detail}" if f.detail else "")
                      for f in group]
            lines.append("")
        if lines[-1] == "":
            lines.pop()
    return "\n".join(lines) + "\n"


def render_json(ctx: ToolsContext, results: list[ServiceResult], fail_on: str) -> dict:
    return {
        "profile": ctx.profile_name or None,
        "failOn": fail_on,
        "breaking": sum(len(r.breaking) for r in results),
        "nonBreaking": sum(len(r.non_breaking) for r in results),
        "unreachable": sum(1 for r in results if r.status == "unreachable"),
        "services": [{
            "service": r.service.name,
            "key": r.service.key,
            "version": r.service.version or None,
            "status": r.status,
            "message": r.message or None,
            "liveUrl": r.url or None,
            "contract": r.contract or None,
            "breaking": len(r.breaking),
            "nonBreaking": len(r.non_breaking),
            "findings": [{"severity": f.severity, "operation": f.operation, "kind": f.kind,
                          "detail": f.detail} for f in r.findings],
        } for r in results],
    }


def print_summary(results: list[ServiceResult]) -> None:
    for r in results:
        if r.status == "skipped":
            print(f"{_title(r.service)}: skipped - {r.message}")
        elif r.status == "unreachable":
            print(f"{_title(r.service)}: live document not available - {r.message}")
        else:
            verdict = "in sync" if not r.findings else \
                f"{len(r.breaking)} breaking, {len(r.non_breaking)} non-breaking"
            print(f"{_title(r.service)}: {verdict}  ({r.url})")
            for finding in r.breaking:
                print(f"  BREAKING  {finding.text()}")


def exit_code(results: list[ServiceResult], fail_on: str, allow_unreachable: bool) -> int:
    if not allow_unreachable and any(r.status == "unreachable" for r in results):
        return EXIT_USAGE
    breaking = any(r.breaking for r in results)
    anything = any(r.findings for r in results)
    if (fail_on == "breaking" and breaking) or (fail_on == "any" and anything):
        return EXIT_FAILED
    return EXIT_OK


def main(argv: list[str] | None = None, environ: dict | None = None) -> int:
    configure_console()
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    add_common_arguments(parser)
    parser.add_argument("--fail-on", choices=("breaking", "any", "none"), default="breaking",
                        help="which differences make the exit code 1 (default: breaking)")
    parser.add_argument("--allow-unreachable", action="store_true",
                        help="a live document that cannot be fetched is reported, not an error")
    parser.add_argument("--save-live", metavar="DIR",
                        help="write the fetched live documents to DIR (<key>.live.json) for "
                             "review; committed contracts are never overwritten")
    parser.add_argument("--json", metavar="FILE", help="write a machine-readable JSON report")
    args = parser.parse_args(argv)

    ctx = load_context(args.config, profile=args.profile, environ=environ)
    services = ctx.select_services(args.service)
    ctx.require_base_urls(s for s in services if s.enabled)

    masker = SecretMasker()
    results = check_services(ctx, services, _optional_credentials(ctx, masker),
                             Path(args.save_live) if args.save_live else None)

    print_summary(results)
    report = ctx.config.reports_dir / REPORT_FILE
    report.parent.mkdir(parents=True, exist_ok=True)
    report.write_text(render_markdown(ctx, results), encoding="utf-8")
    print(f"report: {display_path(report)}")
    if args.save_live:
        print(f"live documents: {display_path(args.save_live)}")
    if args.json:
        Path(args.json).parent.mkdir(parents=True, exist_ok=True)
        Path(args.json).write_text(
            json.dumps(render_json(ctx, results, args.fail_on), indent=2) + "\n", encoding="utf-8")
        print(f"json: {args.json}")

    code = exit_code(results, args.fail_on, args.allow_unreachable)
    if code == EXIT_USAGE:
        print("error: at least one live document could not be fetched "
              "(--allow-unreachable reports it without failing)", file=sys.stderr)
    return code


if __name__ == "__main__":
    sys.exit(run_cli(main))
