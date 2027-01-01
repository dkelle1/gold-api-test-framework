#!/usr/bin/env python3
"""
Generate Postman and Bruno collections from the committed OpenAPI contracts.

Usage:
    python3 tools/generate_collections.py            # both formats
    python3 tools/generate_collections.py --postman  # Postman only
    python3 tools/generate_collections.py --bruno    # Bruno only
    python3 tools/generate_collections.py --check    # exit 1 when the committed files are stale

Output (below the "collections" output directory of the tools config):
    postman/<collectionName>.postman_collection.json
    postman/Local.postman_environment.json
    bruno/  (bruno.json + one .bru file per request)

The generated collections are fully wired:
  - base URLs are environment variables ({{<key>BaseUrl}}, one per service)
  - the login/register requests capture the token into {{accessToken}}
  - every protected request sends Bearer {{accessToken}} automatically
  - request bodies are realistic examples derived from the schemas

The whole service catalog is generated - customer profiles and TEST_* overrides
are ignored - and the output is deterministic: safe to commit and regenerate.
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from openapi_common import (  # noqa: E402
    EXIT_OK, AuthFlow, Endpoint, ExampleHints, Service, ToolsContext, add_common_arguments,
    configure_console, discover_auth_flow, display_path, example_body, load_context,
    report_stale, run_cli, schema_type, stale_generated_files, write_generated_files,
)


def base_url_var(service: Service) -> str:
    return f"{service.key}BaseUrl"


def postman_url(service: Service, endpoint: Endpoint, hints: ExampleHints) -> dict:
    """Build a Postman URL object with path params as :variables."""
    raw_path = endpoint.path
    segments = []
    variables = []
    for seg in raw_path.strip("/").split("/"):
        if seg.startswith("{") and seg.endswith("}"):
            name = seg[1:-1]
            segments.append(f":{name}")
            param = next((p for p in endpoint.path_params if p.get("name") == name), None)
            variables.append({
                "key": name,
                "value": str(example_param_value_safe(param, hints)),
                "description": f"Path parameter ({schema_type(param.get('schema')) or 'string' if param else 'string'})",
            })
        else:
            segments.append(seg)
    host_var = "{{" + base_url_var(service) + "}}"
    return {
        "raw": host_var + "/" + "/".join(segments),
        "host": [host_var],
        "path": segments,
        "variable": variables,
    }


def example_param_value_safe(param: dict | None, hints: ExampleHints) -> object:
    """A sample value for a path parameter: 1 for integers, a name-based hint
    (built-in or "exampleHints" of the tools config) for strings."""
    if param is None:
        return 1
    if schema_type(param.get("schema")) == "integer":
        return 1
    found, value = hints.lookup(param.get("name", ""), "string")
    return value if found else "sample"


def token_capture_script(token_path: list[str]) -> list[str]:
    accessor = "".join(f"?.{p}" for p in token_path)
    return [
        "const data = pm.response.json();",
        f"const token = data{accessor};",
        "if (token) {",
        "    pm.environment.set('accessToken', token);",
        "    console.log('accessToken captured');",
        "}",
    ]


def build_postman_request(service: Service, spec: dict, endpoint: Endpoint,
                          auth_flow: AuthFlow | None, hints: ExampleHints) -> dict:
    body = example_body(spec, endpoint, hints)
    request: dict = {
        "method": endpoint.method,
        "header": [],
        "url": postman_url(service, endpoint, hints),
        "description": f"`{endpoint.method} {endpoint.path}` — operationId: {endpoint.operation_id}",
    }
    if body is not None:
        request["header"].append({"key": "Content-Type", "value": "application/json"})
        # unique credentials on every send so register doesn't 409
        if auth_flow and endpoint in (auth_flow.register_endpoint,):
            for key in body:
                if "username" in key.lower():
                    body[key] = "user_{{$timestamp}}"
                if "email" in key.lower():
                    body[key] = "user_{{$timestamp}}@example.com"
        request["body"] = {
            "mode": "raw",
            "raw": json.dumps(body, indent=2),
            "options": {"raw": {"language": "json"}},
        }
    if not endpoint.requires_auth:
        request["auth"] = {"type": "noauth"}

    item: dict = {"name": f"{endpoint.method} {endpoint.path}", "request": request}

    if auth_flow and endpoint in (auth_flow.register_endpoint, auth_flow.login_endpoint):
        item["event"] = [{
            "listen": "test",
            "script": {"type": "text/javascript",
                       "exec": token_capture_script(auth_flow.token_json_path)},
        }]
    return item


def generate_postman(ctx: ToolsContext, all_specs: list) -> dict[Path, str]:
    """{file: content} of the Postman collection and its Local environment."""
    name = ctx.config.collection_name
    folders = []
    env_values = [{"key": "accessToken", "value": "", "type": "secret", "enabled": True}]

    for service, spec, endpoints in all_specs:
        auth_flow = discover_auth_flow(spec, endpoints) if service.is_auth_issuer else None
        folders.append({
            "name": service.name,
            "description": spec.get("info", {}).get("description", ""),
            "item": [build_postman_request(service, spec, ep, auth_flow, ctx.hints)
                     for ep in endpoints],
        })
        env_values.append({
            "key": base_url_var(service),
            "value": service.default_base_url,
            "type": "default",
            "enabled": True,
        })

    collection = {
        "info": {
            "name": name,
            "description": "Generated from OpenAPI specs by tools/generate_collections.py — do not edit by hand.",
            "schema": "https://schema.getpostman.com/json/collection/v2.1.0/collection.json",
        },
        "auth": {
            "type": "bearer",
            "bearer": [{"key": "token", "value": "{{accessToken}}", "type": "string"}],
        },
        "item": folders,
    }
    environment = {
        "name": f"{name} — Local",
        "values": env_values,
        "_postman_variable_scope": "environment",
    }

    postman_dir = ctx.config.collections_dir / "postman"
    return {
        postman_dir / f"{name}.postman_collection.json": json.dumps(collection, indent=2) + "\n",
        postman_dir / "Local.postman_environment.json": json.dumps(environment, indent=2) + "\n",
    }


# ──────────────────────────────────────────────────────────────────────────────
# Bruno
# ──────────────────────────────────────────────────────────────────────────────

def bru_block(name: str, lines: dict[str, str] | list[str]) -> str:
    if isinstance(lines, dict):
        body = "\n".join(f"  {k}: {v}" for k, v in lines.items())
    else:
        body = "\n".join(f"  {line}" for line in lines)
    return f"{name} {{\n{body}\n}}\n"


def safe_filename(text: str) -> str:
    return "".join(c if c.isalnum() or c in "-_" else "-" for c in text).strip("-")


def build_bru_request(service: Service, spec: dict, endpoint: Endpoint,
                      auth_flow: AuthFlow | None, seq: int, hints: ExampleHints) -> str:
    url = "{{" + base_url_var(service) + "}}" + endpoint.path
    body = example_body(spec, endpoint, hints)
    is_token_endpoint = auth_flow is not None and endpoint in (
        auth_flow.register_endpoint, auth_flow.login_endpoint)

    parts = [bru_block("meta", {
        "name": f"{endpoint.method} {endpoint.path}",
        "type": "http",
        "seq": str(seq),
    })]

    method_block: dict[str, str] = {"url": url}
    if body is not None:
        method_block["body"] = "json"
    method_block["auth"] = "inherit" if endpoint.requires_auth else "none"
    parts.append(bru_block(endpoint.method.lower(), method_block))

    if endpoint.path_params:
        parts.append(bru_block("params:path", {
            p["name"]: str(example_param_value_safe(p, hints)) for p in endpoint.path_params
        }))

    if body is not None:
        if is_token_endpoint and endpoint is auth_flow.register_endpoint:
            for key in body:
                if "username" in key.lower():
                    body[key] = "user_{{uniq}}"
                if "email" in key.lower():
                    body[key] = "user_{{uniq}}@example.com"
        body_json = json.dumps(body, indent=2)
        indented = "\n".join("  " + line for line in body_json.splitlines())
        parts.append(f"body:json {{\n{indented}\n}}\n")

    if is_token_endpoint:
        accessor = "".join(f"?.{p}" for p in auth_flow.token_json_path)
        parts.append(
            "script:pre-request {\n"
            "  bru.setVar('uniq', Date.now().toString());\n"
            "}\n")
        parts.append(
            "script:post-response {\n"
            f"  const token = res.body{accessor};\n"
            "  if (token) {\n"
            "    bru.setEnvVar('accessToken', token);\n"
            "  }\n"
            "}\n")

    return "\n".join(parts)


def generate_bruno(ctx: ToolsContext, all_specs: list) -> dict[Path, str]:
    """{file: content} of the Bruno collection (the directory is owned by the generator)."""
    bruno_dir = ctx.config.collections_dir / "bruno"
    files: dict[Path, str] = {}

    files[bruno_dir / "bruno.json"] = json.dumps({
        "version": "1",
        "name": ctx.config.collection_name,
        "type": "collection",
        "ignore": ["node_modules", ".git"],
    }, indent=2) + "\n"

    # collection-level auth: every request with auth:inherit sends the bearer token
    files[bruno_dir / "collection.bru"] = (
        bru_block("auth", {"mode": "bearer"}) + "\n" +
        bru_block("auth:bearer", {"token": "{{accessToken}}"}))

    env_vars = {"accessToken": ""}
    for service, _, _ in all_specs:
        env_vars[base_url_var(service)] = service.default_base_url
    files[bruno_dir / "environments" / "Local.bru"] = bru_block("vars", env_vars)

    for service, spec, endpoints in all_specs:
        auth_flow = discover_auth_flow(spec, endpoints) if service.is_auth_issuer else None
        for seq, endpoint in enumerate(endpoints, start=1):
            fname = safe_filename(f"{endpoint.method}-{endpoint.path.strip('/')}") + ".bru"
            files[bruno_dir / service.name / fname] = build_bru_request(
                service, spec, endpoint, auth_flow, seq, ctx.hints)

    return files


def main(argv: list[str] | None = None, environ: dict | None = None) -> int:
    configure_console()
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    add_common_arguments(parser, profile=False, service=False)
    parser.add_argument("--postman", action="store_true", help="generate Postman only")
    parser.add_argument("--bruno", action="store_true", help="generate Bruno only")
    parser.add_argument("--check", action="store_true",
                        help="write nothing; exit 1 and list the files that are missing or differ "
                             "from what would be generated")
    args = parser.parse_args(argv)

    # generators always cover the whole catalog as committed: no profile, no TEST_* overrides
    ctx = load_context(args.config, environ=environ, catalog_only=True)
    all_specs = ctx.load_all()
    both = not (args.postman or args.bruno)

    files: dict[Path, str] = {}
    owned_dirs: list[Path] = []
    if args.postman or both:
        files.update(generate_postman(ctx, all_specs))
    if args.bruno or both:
        files.update(generate_bruno(ctx, all_specs))
        owned_dirs.append(ctx.config.collections_dir / "bruno")

    if args.check:
        return report_stale("generate_collections.py",
                            stale_generated_files(files, owned_dirs), len(files))

    write_generated_files(files, owned_dirs)
    if args.postman or both:
        print(f"[postman] wrote {display_path(ctx.config.collections_dir / 'postman')}/")
    if args.bruno or both:
        print(f"[bruno]   wrote {display_path(ctx.config.collections_dir / 'bruno')}/")
    return EXIT_OK


if __name__ == "__main__":
    sys.exit(run_cli(main))
