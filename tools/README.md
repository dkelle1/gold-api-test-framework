# OpenAPI tooling (`tools/`)

Product-agnostic Python utilities driven by OpenAPI contracts: Postman/Bruno collections, k6 load
scripts, a smoke & contract runner, a contract drift check, a schemathesis fuzzing wrapper and an
in-memory mock server. Python 3.10+, standard library only.

The tools know no product. Output folders and example hints come from a tools config
(`openapi-tools.json`), services from the service catalog it points to, and the services of one
deployment from a customer profile (`TEST_PROFILE` / `--profile`). The config is found via
`--config`, then `OPENAPI_TOOLS_CONFIG`, then the nearest `openapi-tools.json` at or above the
current directory.

```bash
python3 tools/smoke_runner.py --list           # what would run
python3 tools/mock_server.py & python3 tools/smoke_runner.py
python3 tools/generate_collections.py && python3 tools/generate_k6.py
python3 tools/generate_collections.py --check && python3 tools/generate_k6.py --check
python3 tools/contract_drift.py                # committed contracts vs running services
python3 -m unittest discover -s tools/tests    # unit tests of the tools (offline)
```

Full reference: **[docs/framework/python-tooling.md](../docs/framework/python-tooling.md)**.
