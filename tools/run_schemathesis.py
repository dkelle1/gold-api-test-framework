#!/usr/bin/env python3
"""
Property-based fuzz & contract testing wrapper around Schemathesis.

Schemathesis reads each OpenAPI contract and auto-generates hundreds of test
cases per endpoint (boundary values, malformed payloads, wrong types),
then verifies the API never 500s, always matches its declared response
schemas, and honours its status codes.

This wrapper handles what Schemathesis can't know on its own:
  - which services are part of the run (service catalog + customer profile)
    and where they live (base URL of the environment / profile)
  - authentication: the configured mode (session token of a freshly registered
    user by default; static token, OAuth2 client credentials or API key via
    TEST_Authentication__*)
  - the tenant header and the default / per-service headers of every request
  - JUnit XML reports (CI-friendly) in <reports>/schemathesis/

Setup:
    pip install -r tools/requirements.txt

Usage:
    python3 tools/run_schemathesis.py                  # fuzz every enabled service
    python3 tools/run_schemathesis.py --service billing --service stock
    python3 tools/run_schemathesis.py --profile acme   # services of a customer profile
    python3 tools/run_schemathesis.py --max-examples 200
    python3 tools/run_schemathesis.py --checks not_a_server_error

Exit code 1 if any service run finds failures, 2 for usage/configuration
errors (including a missing schemathesis installation).
"""

from __future__ import annotations

import argparse
import shutil
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from openapi_common import (  # noqa: E402
    EXIT_FAILED, EXIT_OK, EXIT_USAGE, SecretMasker, Service, ToolsContext, add_common_arguments,
    authenticate, configure_console, display_path, extract_endpoints, load_context, load_spec,
    resolve_auth_settings, run_cli,
)


def find_cli() -> list[str] | None:
    """Locate the schemathesis CLI (or fall back to `python -m schemathesis`)."""
    for name in ("schemathesis", "st"):
        path = shutil.which(name)
        if path:
            return [path]
    try:
        import schemathesis  # noqa: F401
        return [sys.executable, "-m", "schemathesis"]
    except ImportError:
        return None


def build_command(cli: list[str], ctx: ToolsContext, service: Service, junit: Path,
                  auth_header: tuple[str, str] | None, checks: str, max_examples: int,
                  extra: list[str]) -> list[str]:
    """The schemathesis invocation for one service: contract, base URL, tenant /
    default / per-service headers and - when given - the credential."""
    cmd = cli + [
        "run", str(service.contract_path),
        "--base-url", service.base_url,
        "--checks", checks,
        "--hypothesis-max-examples", str(max_examples),
        "--junit-xml", str(junit),
    ]
    headers = ctx.headers_for(service)
    if auth_header is not None:
        headers[auth_header[0]] = auth_header[1]
    for name, value in headers.items():
        cmd += ["--header", f"{name}: {value}"]
    return cmd + list(extra)


def main(argv: list[str] | None = None, environ: dict | None = None) -> int:
    configure_console()
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    add_common_arguments(parser)
    parser.add_argument("--max-examples", type=int, default=50,
                        help="generated cases per endpoint (default: 50)")
    parser.add_argument("--checks", default="all",
                        help="schemathesis checks to run (default: all)")
    parser.add_argument("--extra", nargs=argparse.REMAINDER, default=[],
                        help="extra args passed through to schemathesis")
    args = parser.parse_args(argv)

    ctx = load_context(args.config, profile=args.profile, environ=environ)
    selected = ctx.select_services(args.service)
    for service in selected:
        if not service.enabled:
            print(f"{service.name} skipped: {service.skip_reason}")
    services = [s for s in selected if s.enabled]
    ctx.require_base_urls(services)

    cli = find_cli()
    if cli is None:
        print("schemathesis is not installed.\n"
              "    pip install -r tools/requirements.txt", file=sys.stderr)
        return EXIT_USAGE

    # the credential is only sent to services whose contract protects something
    protected = {
        s.key for s in services
        if any(ep.requires_auth for ep in extract_endpoints(load_spec(s)))}
    settings = resolve_auth_settings(ctx)
    masker = SecretMasker()
    auth_header: tuple[str, str] | None = None
    if protected and settings.mode != "None":
        print(f"authentication: {settings.describe()}")
        outcome = authenticate(ctx, settings, masker, user_prefix="fuzz")
        if not outcome.ok:
            print(f"cannot authenticate - {outcome.label}: {outcome.detail}", file=sys.stderr)
            return EXIT_FAILED
        print(outcome.label)
        auth_header = outcome.header

    report_dir = ctx.config.reports_dir / "schemathesis"
    report_dir.mkdir(parents=True, exist_ok=True)
    overall_rc = EXIT_OK

    for service in services:
        junit = report_dir / f"{service.key}-schemathesis.xml"
        cmd = build_command(cli, ctx, service, junit,
                            auth_header if service.key in protected else None,
                            args.checks, args.max_examples, args.extra)

        print(f"\n-- fuzzing {service.name} @ {service.base_url} "
              f"({args.max_examples} examples per endpoint) --", flush=True)
        rc = subprocess.call(cmd)     # the command line carries the credential: never print it
        if rc != 0:
            overall_rc = EXIT_FAILED
        print(f"junit report: {display_path(junit)}")

    return overall_rc


if __name__ == "__main__":
    sys.exit(run_cli(main))
