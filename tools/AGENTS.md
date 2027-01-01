# AGENTS.md — tools/

Product-agnostic Python utilities driven by OpenAPI contracts (collections, k6, smoke runner,
contract drift check, schemathesis wrapper, mock server). Read the root `AGENTS.md` first; these
rules add to it.

## Rules

- **Standard library only** (Python 3.10+). `schemathesis` is the single optional dependency
  (`requirements.txt`) and only `run_schemathesis.py` may import it. Adding dependencies: ask first.
- **No product knowledge in code** — no service names, routes, ports, sample values or paths of a
  product, not even as a default or in a comment. Services come from the service catalog, the
  services of a deployment from the customer profile (`TEST_PROFILE` / `--profile`), output
  folders and example hints from the tools config. There is **no default config**: lookup is
  `--config` → `OPENAPI_TOOLS_CONFIG` → nearest `openapi-tools.json` at or above the current
  directory (a file with only `"config"` redirects). Shared logic belongs in `openapi_common.py`.
- **One resolution for every tool:** `load_context()` returns services, base URLs, tenant and
  headers; `resolve_auth_settings()` / `authenticate()` the credential. Do not read
  `TEST_*` variables or catalog/profile files anywhere else.
- **Deterministic output** for generators (`generate_collections.py`, `generate_k6.py`): same
  contracts → byte-identical files. They always cover the whole catalog (`catalog_only=True`: no
  profile, no `TEST_*` overrides) and support `--check`, which CI runs.
- **Secrets come from the environment only** (`TEST_Authentication__*`), never from JSON files, and
  never reach the console or a report — register them with `SecretMasker`.
- Every entry point calls `configure_console()` first and runs through `run_cli(main)`; keep
  messages ASCII-friendly.
- Exit codes matter (CI relies on them): `0` ok · `1` failures / stale files / drift ·
  `2` usage, configuration or environment error (raise `ToolError`, never show a traceback).
- JSON contracts only (OpenAPI 3.0 and 3.1). YAML is converted with the C# generator CLI
  (`normalize`), not parsed here.
- Generated artifacts are written to the configured output dirs — never hand-edit them.
- The committed contract is curated: no tool overwrites it (`contract_drift.py --save-live` writes
  elsewhere).

## Verify

```bash
python3 -m py_compile tools/*.py
python3 -m unittest discover -s tools/tests -v          # offline; own fixtures, no product files
python3 tools/smoke_runner.py --list
python3 tools/generate_collections.py && python3 tools/generate_k6.py && git status --short
python3 tools/generate_collections.py --check && python3 tools/generate_k6.py --check
python3 tools/mock_server.py &   python3 tools/smoke_runner.py      # must pass against the mock
```

Behaviour changes need a test in `tools/tests/` (stdlib `unittest`; HTTP only against
`http.server` stubs on `127.0.0.1` with an ephemeral port; fixtures built in a temp directory).

## Document

Behaviour or config changes update `docs/framework/python-tooling.md`.
